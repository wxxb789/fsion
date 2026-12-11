const std = @import("std");
const common = @import("common.zig");
const protocol = @import("protocol.zig");
const Buf = common.Buf;
const is_linux = common.is_linux;
const is_macos = common.is_macos;

const AF_UNIX: u32 = 1;
const SOCK_STREAM: u32 = 1;

pub const ConnectResult = union(enum) {
    connected: i32,
    not_found,
    security_rejected,
};

pub const ReadStatus = enum { ok, eof, eof_at_start, timed_out };

const SockAddrUnLinux = extern struct {
    family: u16,
    path: [108]u8,
};

const SockAddrUnMac = extern struct {
    len: u8,
    family: u8,
    path: [104]u8,
};

extern "c" fn isatty(fd: i32) i32;
extern "c" fn setsid() i32;
extern "c" fn fork() i32;
extern "c" fn execve(path: [*:0]const u8, argv: [*:null]const ?[*:0]const u8, envp: [*:null]const ?[*:0]const u8) i32;
extern "c" fn nanosleep(req: *const std.posix.timespec, rem: ?*std.posix.timespec) i32;
extern "c" fn clock_gettime(clk_id: i32, tp: *std.posix.timespec) i32;
extern "c" fn _NSGetExecutablePath(buf: [*]u8, bufsize: *u32) i32;
extern "c" fn setsockopt(fd: i32, level: i32, optname: i32, optval: *const anyopaque, optlen: u32) i32;
extern "c" fn recv(fd: i32, buf: [*]u8, len: usize, flags: i32) isize;

pub fn nowNs() i64 {
    if (is_linux) {
        var ts: std.os.linux.timespec = undefined;
        _ = std.os.linux.clock_gettime(.MONOTONIC, &ts);
        return @as(i64, ts.sec) * 1_000_000_000 + @as(i64, ts.nsec);
    } else {
        var ts: std.posix.timespec = undefined;
        // macOS CLOCK_MONOTONIC = 6
        _ = clock_gettime(6, &ts);
        return @as(i64, ts.sec) * 1_000_000_000 + @as(i64, ts.nsec);
    }
}

pub fn sleepMs(ms: u32) void {
    if (is_linux) {
        const req = std.os.linux.timespec{
            .sec = @intCast(ms / 1000),
            .nsec = @intCast((ms % 1000) * 1_000_000),
        };
        _ = std.os.linux.nanosleep(&req, null);
    } else {
        const req = std.posix.timespec{
            .sec = @intCast(ms / 1000),
            .nsec = @intCast((ms % 1000) * 1_000_000),
        };
        _ = nanosleep(&req, null);
    }
}

pub fn getPid() u32 {
    if (is_linux) {
        return @intCast(std.os.linux.getpid());
    } else {
        return @intCast(std.c.getpid());
    }
}

pub fn getEuid() u32 {
    if (is_linux) {
        return std.os.linux.geteuid();
    } else {
        return std.c.geteuid();
    }
}

pub fn isStdinRedirected() bool {
    if (is_linux) {
        // TIOCGWINSZ (0x5413) succeeds iff fd 0 is a TTY.
        var ws: [4]u16 = undefined;
        const rc: isize = @bitCast(std.os.linux.ioctl(0, 0x5413, @intFromPtr(&ws)));
        return rc < 0;
    } else {
        return isatty(0) == 0;
    }
}

fn isMacEintr() bool {
    return std.c._errno().* == @intFromEnum(std.c.E.INTR);
}

pub fn writeFd(fd: i32, data: []const u8) bool {
    var off: usize = 0;
    while (off < data.len) {
        const rc: isize = if (is_linux)
            @bitCast(std.os.linux.write(fd, data.ptr + off, data.len - off))
        else
            std.c.write(fd, data.ptr + off, data.len - off);
        if (rc <= 0) {
            if (is_linux and rc == -4) continue; // EINTR
            if (!is_linux and rc < 0 and isMacEintr()) continue;
            return false;
        }
        off += @intCast(rc);
    }
    return true;
}

fn writeSocketAll(fd: i32, data: []const u8) bool {
    if (is_linux) {
        var off: usize = 0;
        while (off < data.len) {
            const rc: isize = @bitCast(std.os.linux.sendto(
                fd,
                data.ptr + off,
                data.len - off,
                std.os.linux.MSG.NOSIGNAL,
                null,
                0,
            ));
            if (rc <= 0) {
                if (rc == -4) continue; // EINTR
                return false;
            }
            off += @intCast(rc);
        }
        return true;
    }
    return writeFd(fd, data);
}

pub fn writeStdout(data: []const u8) void {
    _ = writeFd(1, data);
}

pub fn writeStderr(data: []const u8) void {
    _ = writeFd(2, data);
}

pub fn closeFd(fd: i32) void {
    if (is_linux) {
        _ = std.os.linux.close(fd);
    } else {
        _ = std.c.close(fd);
    }
}

pub fn readFdSome(fd: i32, dst: []u8) isize {
    while (true) {
        const rc: isize = if (is_linux)
            @bitCast(std.os.linux.read(fd, dst.ptr, dst.len))
        else
            std.c.read(fd, dst.ptr, dst.len);
        if (is_linux and rc == -4) continue; // EINTR
        if (!is_linux and rc < 0 and isMacEintr()) continue;
        return rc;
    }
}

pub fn readAllStdin() []u8 {
    var out = Buf{};
    var tmp: [16384]u8 = undefined;
    while (true) {
        const rc = readFdSome(0, &tmp);
        if (rc <= 0) break;
        out.bytes(tmp[0..@intCast(rc)]);
    }
    const s = out.slice();
    if (s.len >= 3 and s[0] == 0xEF and s[1] == 0xBB and s[2] == 0xBF) {
        return out.data[3..out.len];
    }
    return out.data[0..out.len];
}

pub fn getEnvNonEmpty(env_block: [:null]const ?[*:0]const u8, name: []const u8) ?[]const u8 {
    for (env_block) |maybe_entry| {
        const entry = maybe_entry orelse break;
        const s = std.mem.span(entry);
        if (s.len > name.len and s[name.len] == '=' and std.mem.eql(u8, s[0..name.len], name)) {
            const val = s[name.len + 1 ..];
            if (val.len == 0) return null;
            return val;
        }
    }
    return null;
}

pub fn hasEnv(env_block: [:null]const ?[*:0]const u8, name: []const u8) bool {
    return getEnvNonEmpty(env_block, name) != null;
}

pub fn getCwdSlice(buf: []u8) []const u8 {
    if (is_linux) {
        const rc: isize = @bitCast(std.os.linux.getcwd(buf.ptr, buf.len));
        if (rc <= 0) return "";
        return std.mem.sliceTo(buf, 0);
    } else {
        if (std.c.getcwd(buf.ptr, buf.len) == null) return "";
        return std.mem.sliceTo(buf, 0);
    }
}

pub fn writeCwd(req: *Buf) void {
    var buf: [4096]u8 = undefined;
    req.str(getCwdSlice(&buf));
}

pub fn writeEnv(env_block: [:null]const ?[*:0]const u8, req: *Buf) void {
    var count: i32 = 0;
    for (env_block) |maybe_entry| {
        const entry = maybe_entry orelse break;
        const s = std.mem.span(entry);
        if (std.mem.indexOfScalar(u8, s, '=')) |eq| {
            if (eq > 0) count += 1;
        }
    }
    req.i32Le(count);
    for (env_block) |maybe_entry| {
        const entry = maybe_entry orelse break;
        const s = std.mem.span(entry);
        if (std.mem.indexOfScalar(u8, s, '=')) |eq| {
            if (eq > 0) {
                req.str(s[0..eq]);
                req.str(s[eq + 1 ..]);
            }
        }
    }
}

const PathBuffer = struct {
    ptr: [*]u8,
    heap: ?[]u8,
};

fn pathBuffer(path: []const u8, stack: *[4096]u8) ?PathBuffer {
    if (path.len == 0) return null;
    const buf: []u8 = if (path.len < stack.len)
        stack[0..]
    else
        common.osAlloc(path.len + 1);
    @memcpy(buf[0..path.len], path);
    buf[path.len] = 0;
    return .{ .ptr = buf.ptr, .heap = if (path.len < stack.len) null else buf };
}

pub fn isAbsolutePath(path: []const u8) bool {
    return path.len > 0 and path[0] == '/';
}

pub fn fileExists(path: []const u8) bool {
    var stack: [4096]u8 = undefined;
    const buf = pathBuffer(path, &stack) orelse return false;
    defer if (buf.heap) |heap| common.osFree(heap);
    const z: [*:0]const u8 = @ptrCast(buf.ptr);
    if (is_linux) {
        var stx: std.os.linux.Statx = undefined;
        const rc: isize = @bitCast(std.os.linux.statx(
            std.os.linux.AT.FDCWD,
            z,
            0,
            .{ .TYPE = true },
            &stx,
        ));
        if (rc < 0) return false;
        return (stx.mode & 0o170000) != 0o040000;
    } else {
        var st: std.c.Stat = undefined;
        if (std.c.fstatat(std.c.AT.FDCWD, z, &st, 0) != 0) return false;
        return (st.mode & 0o170000) != 0o040000;
    }
}

pub fn dirExists(path: []const u8) bool {
    var stack: [4096]u8 = undefined;
    const buf = pathBuffer(path, &stack) orelse return false;
    defer if (buf.heap) |heap| common.osFree(heap);
    const z: [*:0]const u8 = @ptrCast(buf.ptr);
    if (is_linux) {
        var stx: std.os.linux.Statx = undefined;
        const rc: isize = @bitCast(std.os.linux.statx(
            std.os.linux.AT.FDCWD,
            z,
            0,
            .{ .TYPE = true },
            &stx,
        ));
        if (rc < 0) return false;
        return (stx.mode & 0o170000) == 0o040000;
    } else {
        var st: std.c.Stat = undefined;
        if (std.c.fstatat(std.c.AT.FDCWD, z, &st, 0) != 0) return false;
        return (st.mode & 0o170000) == 0o040000;
    }
}

pub fn getFullPath(path: []const u8) ?[]u8 {
    var raw = Buf{};
    defer raw.deinit();
    if (path.len > 0 and path[0] == '/') {
        raw.bytes(path);
    } else {
        var cwd_buf: [4096]u8 = undefined;
        const cwd = getCwdSlice(&cwd_buf);
        if (cwd.len == 0) return null;
        raw.bytes(cwd);
        if (cwd[cwd.len - 1] != '/') raw.u8Val('/');
        raw.bytes(path);
    }
    var out = Buf{};
    defer out.deinit();
    var it = std.mem.splitScalar(u8, raw.slice(), '/');
    while (it.next()) |seg| {
        if (seg.len == 0 or std.mem.eql(u8, seg, ".")) continue;
        if (std.mem.eql(u8, seg, "..")) {
            if (out.len > 0) {
                out.len = std.mem.lastIndexOfScalar(u8, out.data[0..out.len], '/') orelse 0;
            }
        } else {
            out.u8Val('/');
            out.bytes(seg);
        }
    }
    if (out.len == 0) out.u8Val('/');
    return common.dupBytes(out.slice());
}

pub fn getExeDirectory(out: []u8) ?[]const u8 {
    if (is_linux) {
        const rc: isize = @bitCast(std.os.linux.readlink("/proc/self/exe", out.ptr, out.len - 1));
        if (rc <= 0) return null;
        var len: usize = @intCast(rc);
        while (len > 0 and out[len - 1] != '/') len -= 1;
        return out[0..len];
    } else {
        var sz: u32 = @intCast(out.len - 1);
        if (_NSGetExecutablePath(out.ptr, &sz) != 0) return null;
        var len = std.mem.indexOfScalar(u8, out[0..out.len], 0) orelse return null;
        while (len > 0 and out[len - 1] != '/') len -= 1;
        return out[0..len];
    }
}

pub fn findDaemonBinary(env_block: [:null]const ?[*:0]const u8) ?[]u8 {
    if (getEnvNonEmpty(env_block, "FSIOND_PATH")) |env_path| {
        return common.dupBytes(env_path);
    }
    var dir_buf: [4096]u8 = undefined;
    const dir = getExeDirectory(&dir_buf) orelse return null;
    var b = Buf{};
    b.bytes(dir);
    b.bytes("fsiond");
    if (fileExists(b.slice())) {
        return b.data[0..b.len];
    }
    b.deinit();
    return null;
}

pub fn spawnDetachedDaemon(daemon_path: []const u8, args: []const []const u8, env_block: [:null]const ?[*:0]const u8) bool {
    var path_z_buf = Buf{};
    defer path_z_buf.deinit();
    path_z_buf.bytes(daemon_path);
    path_z_buf.u8Val(0);
    const path_z: [*:0]const u8 = @ptrCast(path_z_buf.data.ptr);

    // Build null-terminated argv array (argv[0] = daemon_path).
    const argv_raw = common.osAlloc((args.len + 2) * @sizeOf(?[*:0]const u8));
    defer common.osFree(argv_raw);
    const argv_ptrs: [*]?[*:0]const u8 = @ptrCast(@alignCast(argv_raw.ptr));
    argv_ptrs[0] = path_z;

    const arg_bufs_raw = common.osAlloc(args.len * @sizeOf(Buf));
    defer common.osFree(arg_bufs_raw);
    const arg_bufs: [*]Buf = @ptrCast(@alignCast(arg_bufs_raw.ptr));
    for (args, 0..) |a, idx| {
        arg_bufs[idx] = Buf{};
        arg_bufs[idx].bytes(a);
        arg_bufs[idx].u8Val(0);
        argv_ptrs[idx + 1] = @ptrCast(arg_bufs[idx].data.ptr);
    }
    defer {
        for (0..args.len) |idx| arg_bufs[idx].deinit();
    }
    argv_ptrs[args.len + 1] = null;
    // Build directory path for chdir(daemon_dir) in child (parity with Ipc.fs).
    var dir_end: usize = daemon_path.len;
    while (dir_end > 0 and daemon_path[dir_end - 1] != '/') dir_end -= 1;
    var dir_z_buf = Buf{};
    defer dir_z_buf.deinit();
    if (dir_end > 0) {
        dir_z_buf.bytes(daemon_path[0..dir_end]);
        dir_z_buf.u8Val(0);
    }

    const pid: isize = if (is_linux) @bitCast(std.os.linux.fork()) else fork();
    if (pid < 0) return false;
    if (pid > 0) return true;

    // Child process: detach into new session, chdir to daemon dir, redirect stdio to /dev/null, exec daemon.
    if (is_linux) {
        _ = std.os.linux.setsid();
        if (dir_z_buf.len > 1) _ = std.os.linux.chdir(@ptrCast(dir_z_buf.data.ptr));
        const devnull: isize = @bitCast(std.os.linux.open("/dev/null", .{ .ACCMODE = .RDWR }, 0));
        if (devnull >= 0) {
            const dn: i32 = @intCast(devnull);
            _ = std.os.linux.dup2(dn, 0);
            _ = std.os.linux.dup2(dn, 1);
            _ = std.os.linux.dup2(dn, 2);
            if (dn > 2) _ = std.os.linux.close(dn);
        }
        _ = std.os.linux.execve(path_z, @ptrCast(argv_ptrs), @ptrCast(env_block.ptr));
        std.os.linux.exit_group(127);
    } else {
        _ = setsid();
        if (dir_z_buf.len > 1) _ = std.c.chdir(@ptrCast(dir_z_buf.data.ptr));
        const dn = std.c.open("/dev/null", .{ .ACCMODE = .RDWR });
        if (dn >= 0) {
            _ = std.c.dup2(dn, 0);
            _ = std.c.dup2(dn, 1);
            _ = std.c.dup2(dn, 2);
            if (dn > 2) _ = std.c.close(dn);
        }
        _ = execve(path_z, @ptrCast(argv_ptrs), @ptrCast(env_block.ptr));
        std.c._exit(127);
    }
}

pub fn formatDefaultEndpoint(fingerprint: []const u8, out: []u8) ?[]const u8 {
    var uid_buf: [24]u8 = undefined;
    const uid_s = common.formatU64(getEuid(), &uid_buf);
    const total = 7 + uid_s.len + 1 + fingerprint.len;
    if (total > out.len) return null;
    var pos: usize = 0;
    @memcpy(out[pos .. pos + 7], "fsion-u");
    pos += 7;
    @memcpy(out[pos .. pos + uid_s.len], uid_s);
    pos += uid_s.len;
    out[pos] = '-';
    pos += 1;
    @memcpy(out[pos .. pos + fingerprint.len], fingerprint);
    pos += fingerprint.len;
    return out[0..pos];
}

const DirCheck = enum { ok, missing, unsafe };

fn verifyPrivateSocketDir(dir_z: [*:0]const u8) DirCheck {
    const my_uid = getEuid();
    if (is_linux) {
        var stx: std.os.linux.Statx = undefined;
        const rc: isize = @bitCast(std.os.linux.statx(
            std.os.linux.AT.FDCWD,
            dir_z,
            std.os.linux.AT.SYMLINK_NOFOLLOW,
            .{ .TYPE = true, .MODE = true, .UID = true },
            &stx,
        ));
        if (rc < 0) {
            if (rc == -2 or rc == -20) return .missing;
            return .unsafe;
        }
        if (!stx.mask.TYPE or !stx.mask.MODE or !stx.mask.UID) return .unsafe;
        if ((stx.mode & 0o170000) != 0o040000) return .unsafe;
        if (stx.uid != my_uid) return .unsafe;
        if ((stx.mode & 0o077) != 0) return .unsafe;
        return .ok;
    } else {
        var st: std.c.Stat = undefined;
        if (std.c.fstatat(std.c.AT.FDCWD, dir_z, &st, std.c.AT.SYMLINK_NOFOLLOW) != 0) {
            const err = std.c._errno().*;
            if (err == @intFromEnum(std.c.E.NOENT) or err == @intFromEnum(std.c.E.NOTDIR)) return .missing;
            return .unsafe;
        }
        if ((st.mode & 0o170000) != 0o040000) return .unsafe;
        if (st.uid != my_uid) return .unsafe;
        if ((st.mode & 0o077) != 0) return .unsafe;
        return .ok;
    }
}

const SocketPathResult = union(enum) {
    path: []const u8,
    missing,
    unsafe,
};

fn buildDirPath(base_root: []const u8, uid_s: []const u8, out: []u8) ?usize {
    var root_len = base_root.len;
    while (root_len > 1 and base_root[root_len - 1] == '/') root_len -= 1;
    const total = root_len + 7 + uid_s.len;
    if (total + 1 > out.len) return null;
    var pos: usize = 0;
    @memcpy(out[pos .. pos + root_len], base_root[0..root_len]);
    pos += root_len;
    @memcpy(out[pos .. pos + 7], "/fsion-");
    pos += 7;
    @memcpy(out[pos .. pos + uid_s.len], uid_s);
    pos += uid_s.len;
    out[pos] = 0;
    return pos;
}

const SocketLayout = struct { dir: []const u8, name: []const u8 };

// Mirrors Ipc.fs socketPath: direct "<dir>/<sanitized>.sock" when the whole path
// fits in 100 bytes, else "<dir>/fsion-<sha256[0..16]>.sock" (falling back to
// /tmp/fsion-<uid> when the primary directory cannot fit the shortened name).
fn buildSocketLayout(env_block: [:null]const ?[*:0]const u8, endpoint: []const u8, out: []u8) ?SocketLayout {
    var uid_buf: [24]u8 = undefined;
    const uid_s = common.formatU64(getEuid(), &uid_buf);

    const base_root = getEnvNonEmpty(env_block, "XDG_RUNTIME_DIR") orelse getEnvNonEmpty(env_block, "TMPDIR") orelse "/tmp";

    var san_buf = Buf{};
    defer san_buf.deinit();
    san_buf.ensure(endpoint.len);
    for (endpoint) |c| san_buf.u8Val(common.sanitizeChar(c));
    const san_s = san_buf.slice();

    var dir_len = buildDirPath(base_root, uid_s, out) orelse return null;
    if (dir_len + 1 + san_s.len + 5 <= 100) {
        const name_len = 1 + san_s.len + 5;
        if (dir_len + name_len + 1 > out.len) return null;
        out[dir_len] = '/';
        @memcpy(out[dir_len + 1 ..][0..san_s.len], san_s);
        @memcpy(out[dir_len + 1 + san_s.len ..][0..5], ".sock");
        return .{ .dir = out[0..dir_len], .name = out[dir_len..][0..name_len] };
    }

    // Long socket path (> 100 bytes): mirror Ipc.fs SHA-256 shortening ("fsion-<sha256[0..16]>.sock").
    var digest: [32]u8 = undefined;
    std.crypto.hash.sha2.Sha256.hash(san_s, &digest, .{});
    var hex_buf: [16]u8 = undefined;
    const hash16 = common.formatHexLower(digest[0..8], &hex_buf);

    // Check if base_dir + "/fsion-0123456789abcdef.sock" fits in <= 100 bytes; otherwise use /tmp/fsion-<uid>.
    if (dir_len + 28 > 100) {
        dir_len = buildDirPath("/tmp", uid_s, out) orelse return null;
    }
    const name_len = 28;
    if (dir_len + name_len + 1 > out.len) return null;
    out[dir_len] = '/';
    @memcpy(out[dir_len + 1 ..][0..6], "fsion-");
    @memcpy(out[dir_len + 7 ..][0..16], hash16);
    @memcpy(out[dir_len + 23 ..][0..5], ".sock");
    return .{ .dir = out[0..dir_len], .name = out[dir_len..][0..name_len] };
}

fn resolveSocketPath(env_block: [:null]const ?[*:0]const u8, endpoint: []const u8, out: []u8) SocketPathResult {
    var layout_buf: [256]u8 = undefined;
    const layout = buildSocketLayout(env_block, endpoint, &layout_buf) orelse return .missing;

    var dir_z: [160]u8 = undefined;
    if (layout.dir.len + 1 > dir_z.len) return .missing;
    @memcpy(dir_z[0..layout.dir.len], layout.dir);
    dir_z[layout.dir.len] = 0;

    switch (verifyPrivateSocketDir(@ptrCast(&dir_z))) {
        .ok => {},
        .missing => return .missing,
        .unsafe => return .unsafe,
    }

    const total = layout.dir.len + layout.name.len;
    if (total + 1 > out.len) return .missing;
    @memcpy(out[0..layout.dir.len], layout.dir);
    @memcpy(out[layout.dir.len..][0..layout.name.len], layout.name);
    out[total] = 0;
    return .{ .path = out[0..total] };
}

const DirEnsure = enum { ok, unsafe, failed };

fn ensurePrivateSocketDir(dir_z: [*:0]const u8) DirEnsure {
    if (is_linux) {
        const rc = std.os.linux.mkdir(dir_z, 0o700);
        const err = std.os.linux.errno(rc);
        if (err != .SUCCESS and err != .EXIST) return .failed;
    } else {
        if (std.c.mkdir(dir_z, 0o700) != 0 and std.c._errno().* != @intFromEnum(std.c.E.EXIST)) return .failed;
    }
    return switch (verifyPrivateSocketDir(dir_z)) {
        .ok => .ok,
        .missing => .failed,
        .unsafe => .unsafe,
    };
}

fn buildLockPath(dir: []const u8, sock_name: []const u8, out: []u8) ?[*:0]const u8 {
    const without_suffix = if (std.mem.endsWith(u8, sock_name, ".sock")) sock_name[0 .. sock_name.len - 5] else sock_name;
    const base = if (without_suffix.len > 0 and without_suffix[0] == '/') without_suffix[1..] else without_suffix;
    const prefix = "/autostart-";
    const suffix = ".lock";
    const total = dir.len + prefix.len + base.len + suffix.len;
    if (total + 1 > out.len) return null;
    var pos: usize = 0;
    @memcpy(out[pos..][0..dir.len], dir);
    pos += dir.len;
    @memcpy(out[pos..][0..prefix.len], prefix);
    pos += prefix.len;
    @memcpy(out[pos..][0..base.len], base);
    pos += base.len;
    @memcpy(out[pos..][0..suffix.len], suffix);
    pos += suffix.len;
    out[pos] = 0;
    return @ptrCast(out.ptr);
}

const OpenLockResult = union(enum) {
    opened: i32,
    unsafe,
    failed,
};

fn openLockFile(path_z: [*:0]const u8) OpenLockResult {
    const fd = std.posix.openatZ(
        std.posix.AT.FDCWD,
        path_z,
        .{ .ACCMODE = .RDWR, .CREAT = true, .CLOEXEC = true, .NOFOLLOW = true },
        0o600,
    ) catch |err| switch (err) {
        error.SymLinkLoop, error.IsDir, error.NotDir => return .unsafe,
        else => return .failed,
    };
    return .{ .opened = @intCast(fd) };
}

const LockCheck = enum { ok, bad };

fn verifyLockFd(fd: i32) LockCheck {
    const my_uid = getEuid();
    if (is_linux) {
        const mask = std.os.linux.STATX{ .TYPE = true, .MODE = true, .UID = true };
        var stx: std.os.linux.Statx = undefined;
        const rc: isize = @bitCast(std.os.linux.statx(fd, "", std.os.linux.AT.EMPTY_PATH, mask, &stx));
        if (rc < 0) return .bad;
        if (!stx.mask.TYPE or !stx.mask.MODE or !stx.mask.UID) return .bad;
        if ((stx.mode & 0o170000) != 0o100000) return .bad;
        if (stx.uid != my_uid) return .bad;
        return .ok;
    } else {
        var st: std.c.Stat = undefined;
        if (std.c.fstat(fd, &st) != 0) return .bad;
        if ((st.mode & 0o170000) != 0o100000) return .bad;
        if (st.uid != my_uid) return .bad;
        return .ok;
    }
}

const FlockOutcome = enum { acquired, busy, failed };

fn tryFlock(fd: i32) FlockOutcome {
    const op: i32 = std.posix.LOCK.EX | std.posix.LOCK.NB;
    if (is_linux) {
        const rc = std.os.linux.flock(fd, op);
        return switch (std.os.linux.errno(rc)) {
            .SUCCESS => .acquired,
            .AGAIN => .busy,
            else => .failed,
        };
    } else {
        if (std.c.flock(fd, op) == 0) return .acquired;
        if (std.c._errno().* == @intFromEnum(std.c.E.AGAIN)) return .busy;
        return .failed;
    }
}

fn unlockFd(fd: i32) void {
    if (is_linux) {
        _ = std.os.linux.flock(fd, std.posix.LOCK.UN);
    } else {
        _ = std.c.flock(fd, std.posix.LOCK.UN);
    }
}

fn setPrivateLockMode(fd: i32) void {
    if (is_linux) {
        _ = std.os.linux.fchmod(fd, 0o600);
    } else {
        _ = std.c.fchmod(fd, 0o600);
    }
}

// Cross-process cold-start lease next to the canonical socket. Callers may
// connect while another process owns the lease but must never spawn without it.
pub const AutoStartLock = struct {
    fd: i32 = -1,
    acquired: bool = false,
    refused: bool = false,

    pub fn acquire(env_block: [:null]const ?[*:0]const u8, endpoint: []const u8, timeout_ms: u32) AutoStartLock {
        var layout_buf: [256]u8 = undefined;
        const layout = buildSocketLayout(env_block, endpoint, &layout_buf) orelse return .{};

        var dir_z: [160]u8 = undefined;
        if (layout.dir.len + 1 > dir_z.len) return .{};
        @memcpy(dir_z[0..layout.dir.len], layout.dir);
        dir_z[layout.dir.len] = 0;
        switch (ensurePrivateSocketDir(@ptrCast(&dir_z))) {
            .ok => {},
            .unsafe => return .{ .refused = true },
            .failed => return .{},
        }

        var lock_path_buf: [256]u8 = undefined;
        const lock_path = buildLockPath(layout.dir, layout.name, &lock_path_buf) orelse return .{};
        const fd = switch (openLockFile(lock_path)) {
            .opened => |opened_fd| opened_fd,
            .unsafe => return .{ .refused = true },
            .failed => return .{},
        };
        if (verifyLockFd(fd) != .ok) {
            closeFd(fd);
            return .{ .refused = true };
        }
        setPrivateLockMode(fd);

        const deadline_ns = nowNs() + @as(i64, timeout_ms) * 1_000_000;
        while (true) {
            switch (tryFlock(fd)) {
                .acquired => return .{ .fd = fd, .acquired = true },
                .failed => {
                    closeFd(fd);
                    return .{};
                },
                .busy => {},
            }
            if (nowNs() >= deadline_ns) {
                closeFd(fd);
                return .{};
            }
            sleepMs(10);
        }
    }

    pub fn release(self: *AutoStartLock) void {
        if (self.fd < 0) return;
        if (self.acquired) unlockFd(self.fd);
        closeFd(self.fd);
        self.fd = -1;
        self.acquired = false;
    }
};

pub fn connectEndpointOnce(env_block: [:null]const ?[*:0]const u8, endpoint: []const u8) ConnectResult {
    var spath_buf: [128]u8 = undefined;
    const spath = switch (resolveSocketPath(env_block, endpoint, &spath_buf)) {
        .path => |p| p,
        .missing => return .not_found,
        .unsafe => return .security_rejected,
    };
    if (spath.len >= 104) return .not_found;
    const fd_signed: isize = if (is_linux)
        @bitCast(std.os.linux.socket(AF_UNIX, SOCK_STREAM | std.os.linux.SOCK.CLOEXEC, 0))
    else
        std.c.socket(AF_UNIX, SOCK_STREAM, 0);
    if (fd_signed < 0) return .not_found;
    const fd: i32 = @intCast(fd_signed);

    if (is_macos) {
        if (std.c.fcntl(fd, std.c.F.SETFD, @as(c_int, std.c.FD_CLOEXEC)) != 0) {
            closeFd(fd);
            return .not_found;
        }
        var one: c_int = 1;
        if (setsockopt(fd, std.c.SOL.SOCKET, std.c.SO.NOSIGPIPE, &one, @sizeOf(c_int)) != 0) {
            closeFd(fd);
            return .not_found;
        }
        var addr = SockAddrUnMac{
            .len = @intCast(@sizeOf(SockAddrUnMac)),
            .family = @intCast(AF_UNIX),
            .path = @splat(0),
        };
        @memcpy(addr.path[0..spath.len], spath);
        if (std.c.connect(fd, @ptrCast(&addr), @intCast(@sizeOf(SockAddrUnMac))) != 0) {
            closeFd(fd);
            return .not_found;
        }
    } else {
        var addr = SockAddrUnLinux{
            .family = @intCast(AF_UNIX),
            .path = @splat(0),
        };
        @memcpy(addr.path[0..spath.len], spath);
        const rc: isize = @bitCast(std.os.linux.connect(fd, @ptrCast(&addr), @intCast(2 + spath.len + 1)));
        if (rc != 0) {
            closeFd(fd);
            return .not_found;
        }
    }
    return .{ .connected = fd };
}

pub fn connectEndpointWithTimeout(env_block: [:null]const ?[*:0]const u8, endpoint: []const u8, timeout_ms: u32) ConnectResult {
    const start_ns = nowNs();
    const deadline_ns = start_ns + @as(i64, timeout_ms) * 1_000_000;
    while (true) {
        const res = connectEndpointOnce(env_block, endpoint);
        switch (res) {
            .connected, .security_rejected => return res,
            .not_found => {},
        }
        if (nowNs() >= deadline_ns) return .not_found;
        sleepMs(15);
    }
}

// One outstanding stdin pull; reads stay on the evaluation thread, so no pump
// thread and no cross-thread buffer ownership is needed on POSIX.
pub const StdinPending = struct {
    bytes: usize = 0,

    pub fn request(self: *StdinPending, max_bytes: usize) bool {
        self.bytes = max_bytes;
        return true;
    }

    pub fn stop(self: *StdinPending) void {
        _ = self;
    }
};

// Owns the connected fd, one reusable response buffer, and every read/write of
// the request-response stream (including stdin StdinChunk writes).
pub const Connection = struct {
    fd: i32,
    resp_buf: []u8 = &.{},
    frame_len: usize = 0,

    pub fn init(fd: i32) Connection {
        return .{ .fd = fd };
    }

    pub fn deinit(self: *Connection) void {
        if (self.resp_buf.len > 0) common.osFree(self.resp_buf);
        self.resp_buf = &.{};
        closeFd(self.fd);
    }

    pub fn isAlive(self: *Connection) bool {
        var pfd = [1]std.posix.pollfd{.{
            .fd = self.fd,
            .events = std.posix.POLL.IN,
            .revents = 0,
        }};
        while (true) {
            const rc: isize = if (is_linux)
                @bitCast(std.os.linux.poll(&pfd, 1, 0))
            else
                std.c.poll(&pfd, 1, 0);
            if (rc < 0) {
                if (is_linux and rc == -4) continue;
                if (!is_linux and isMacEintr()) continue;
                return false;
            }
            if (rc == 0) return true;
            if ((pfd[0].revents & (std.posix.POLL.ERR | std.posix.POLL.HUP | std.posix.POLL.NVAL)) != 0) {
                return false;
            }
            if ((pfd[0].revents & std.posix.POLL.IN) != 0) {
                var peek_byte: [1]u8 = undefined;
                while (true) {
                    const prc: isize = if (is_linux)
                        @bitCast(std.os.linux.recvfrom(
                            self.fd,
                            &peek_byte,
                            1,
                            std.os.linux.MSG.PEEK | std.os.linux.MSG.DONTWAIT,
                            null,
                            null,
                        ))
                    else
                        recv(self.fd, &peek_byte, 1, std.c.MSG.PEEK | std.c.MSG.DONTWAIT);
                    if (prc < 0) {
                        if (is_linux and prc == -4) continue;
                        if (!is_linux and isMacEintr()) continue;
                        return false;
                    }
                    return prc > 0;
                }
            }
            return true;
        }
    }

    pub fn writeAll(self: *Connection, data: []const u8) bool {
        return writeSocketAll(self.fd, data);
    }

    pub fn readFrame(self: *Connection, deadline_ns: ?i64, stdin: ?*StdinPending) ReadStatus {
        var hdr: [4]u8 = undefined;
        const hst = self.readExact(&hdr, deadline_ns, stdin, true);
        if (hst != .ok) return hst;
        const plen = std.mem.readInt(i32, &hdr, .little);
        if (plen <= 0 or plen > common.MAX_FRAME_LENGTH) return .eof;
        self.frame_len = @intCast(plen);
        if (self.resp_buf.len < self.frame_len) {
            if (self.resp_buf.len > 0) common.osFree(self.resp_buf);
            self.resp_buf = common.osAlloc(self.frame_len);
        }
        return self.readExact(self.resp_buf[0..self.frame_len], deadline_ns, stdin, false);
    }

    pub fn frameData(self: *Connection) []u8 {
        return self.resp_buf[0..self.frame_len];
    }

    pub fn detachFrame(self: *Connection) []u8 {
        const buf = self.resp_buf;
        self.resp_buf = &.{};
        self.frame_len = 0;
        return buf;
    }

    fn readExact(self: *Connection, dst: []u8, deadline_ns: ?i64, stdin: ?*StdinPending, allow_first_byte_eof: bool) ReadStatus {
        var off: usize = 0;
        while (off < dst.len) {
            if (stdin) |pending| {
                if (pending.bytes > 0) {
                    const ready = pollConnOrStdin(self.fd, true, deadline_ns);
                    if ((ready & 4) != 0) return .timed_out;
                    if (ready == 0) return .eof;
                    if ((ready & 2) != 0 and (ready & 1) == 0) {
                        const tmp = common.osAlloc(pending.bytes);
                        defer common.osFree(tmp);
                        const rc = readFdSome(0, tmp);
                        const got: usize = if (rc > 0) @intCast(rc) else 0;
                        var chunk = protocol.buildStdinChunkFrame(tmp[0..got], got == 0);
                        defer chunk.deinit();
                        pending.bytes = 0;
                        if (!self.writeAll(chunk.slice())) return .eof;
                        continue;
                    }
                }
            }
            if (deadline_ns) |dl| {
                const mask = pollConnOrStdin(self.fd, false, dl);
                if ((mask & 4) != 0) return .timed_out;
                if ((mask & 1) == 0) return .eof;
            }
            const rc = readFdSome(self.fd, dst[off..]);
            if (rc <= 0) return if (allow_first_byte_eof and off == 0) .eof_at_start else .eof;
            off += @intCast(rc);
        }
        return .ok;
    }
};

pub fn pollConnOrStdin(conn_fd: i32, stdin_pending: bool, deadline_ns: ?i64) u32 {
    const nfds: usize = if (stdin_pending) 2 else 1;
    while (true) {
        var fds: [2]std.posix.pollfd = .{
            .{ .fd = conn_fd, .events = std.posix.POLL.IN, .revents = 0 },
            .{ .fd = 0, .events = std.posix.POLL.IN, .revents = 0 },
        };
        var timeout_ms: i32 = -1;
        if (deadline_ns) |dl| {
            const rem_ns = dl - nowNs();
            if (rem_ns <= 0) return 4; // timeout bit
            timeout_ms = @intCast(@min(@divTrunc(rem_ns + 999_999, 1_000_000), 0x7FFFFFFF));
        }
        const rc: isize = if (is_linux)
            @bitCast(std.os.linux.poll(&fds, @intCast(nfds), timeout_ms))
        else
            std.c.poll(&fds, @intCast(nfds), timeout_ms);
        if (rc == 0) return 4; // timeout
        if (rc < 0) {
            if (is_linux and rc == -4) continue; // EINTR
            if (!is_linux and isMacEintr()) continue;
            return 0;
        }
        var mask: u32 = 0;
        if (fds[0].revents != 0) mask |= 1;
        if (stdin_pending and fds[1].revents != 0) mask |= 2;
        return mask;
    }
}
