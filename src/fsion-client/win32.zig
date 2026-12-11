const std = @import("std");
const common = @import("common.zig");
const protocol = @import("protocol.zig");
const Buf = common.Buf;

pub const HANDLE = *anyopaque;
pub const INVALID_HANDLE_VALUE: HANDLE = @ptrFromInt(@as(usize, @bitCast(@as(isize, -1))));
const CURRENT_PROCESS: HANDLE = @ptrFromInt(@as(usize, @bitCast(@as(isize, -1))));
const GENERIC_READ: u32 = 0x80000000;
const GENERIC_WRITE: u32 = 0x40000000;
const READ_CONTROL: u32 = 0x00020000;
const OPEN_EXISTING: u32 = 3;
const SECURITY_SQOS_PRESENT: u32 = 0x00100000;
const SECURITY_IDENTIFICATION: u32 = 0x00010000;
const FILE_FLAG_OVERLAPPED: u32 = 0x40000000;
const ERROR_PIPE_BUSY: u32 = 231;
const ERROR_IO_PENDING: u32 = 997;
const OWNER_SECURITY_INFORMATION: u32 = 0x00000001;
const TOKEN_QUERY: u32 = 0x0008;
const TOKEN_INFO_OWNER: u32 = 4;
const STATUS_BUFFER_TOO_SMALL: i32 = @bitCast(@as(u32, 0xC0000023));
const CP_UTF8: u32 = 65001;
const INFINITE: u32 = 0xFFFFFFFF;
const WAIT_OBJECT_0: u32 = 0x00000000;
const WAIT_ABANDONED: u32 = 0x00000080;
const WAIT_TIMEOUT: u32 = 0x00000102;
const STD_INPUT_HANDLE: u32 = @bitCast(@as(i32, -10));
const STD_OUTPUT_HANDLE: u32 = @bitCast(@as(i32, -11));
const STD_ERROR_HANDLE: u32 = @bitCast(@as(i32, -12));
const FILE_TYPE_CHAR: u32 = 0x0002;
const FILE_TYPE_UNKNOWN: u32 = 0x0000;
const INVALID_FILE_ATTRIBUTES: u32 = 0xFFFFFFFF;
const FILE_ATTRIBUTE_DIRECTORY: u32 = 0x10;
const CREATE_NO_WINDOW: u32 = 0x08000000;
const DETACHED_PROCESS: u32 = 0x00000008;
const CREATE_NEW_PROCESS_GROUP: u32 = 0x00000200;
const STARTF_USESTDHANDLES: u32 = 0x00000100;

pub const ConnectResult = union(enum) {
    connected: HANDLE,
    not_found,
    security_rejected,
};

const OVERLAPPED = extern struct {
    Internal: usize = 0,
    InternalHigh: usize = 0,
    Offset: u32 = 0,
    OffsetHigh: u32 = 0,
    hEvent: ?HANDLE = null,
};

const CRITICAL_SECTION = extern struct {
    DebugInfo: ?*anyopaque = null,
    LockCount: i32 = 0,
    RecursionCount: i32 = 0,
    OwningThread: ?HANDLE = null,
    LockSemaphore: ?HANDLE = null,
    SpinCount: usize = 0,
};

const STARTUPINFOW = extern struct {
    cb: u32 = @sizeOf(STARTUPINFOW),
    lpReserved: ?[*]u16 = null,
    lpDesktop: ?[*]u16 = null,
    lpTitle: ?[*]u16 = null,
    dwX: u32 = 0,
    dwY: u32 = 0,
    dwXSize: u32 = 0,
    dwYSize: u32 = 0,
    dwXCountChars: u32 = 0,
    dwYCountChars: u32 = 0,
    dwFillAttribute: u32 = 0,
    dwFlags: u32 = 0,
    wShowWindow: u16 = 0,
    cbReserved2: u16 = 0,
    lpReserved2: ?[*]u8 = null,
    hStdInput: ?HANDLE = null,
    hStdOutput: ?HANDLE = null,
    hStdError: ?HANDLE = null,
};

const PROCESS_INFORMATION = extern struct {
    hProcess: ?HANDLE = null,
    hThread: ?HANDLE = null,
    dwProcessId: u32 = 0,
    dwThreadId: u32 = 0,
};

extern "kernel32" fn GetStdHandle(nStdHandle: u32) callconv(.winapi) ?HANDLE;
extern "kernel32" fn GetFileType(h: HANDLE) callconv(.winapi) u32;
extern "kernel32" fn GetConsoleMode(h: HANDLE, mode: *u32) callconv(.winapi) i32;
extern "kernel32" fn GetConsoleOutputCP() callconv(.winapi) u32;
extern "kernel32" fn SetConsoleOutputCP(cp: u32) callconv(.winapi) i32;
extern "kernel32" fn GetCommandLineW() callconv(.winapi) [*:0]const u16;
extern "kernel32" fn GetModuleFileNameW(hModule: ?HANDLE, lpFilename: [*]u16, nSize: u32) callconv(.winapi) u32;
extern "kernel32" fn GetCurrentDirectoryW(nBufferLength: u32, lpBuffer: ?[*]u16) callconv(.winapi) u32;
extern "kernel32" fn GetFullPathNameW(lpFileName: [*:0]const u16, nBufferLength: u32, lpBuffer: [*]u16, lpFilePart: ?*?[*]u16) callconv(.winapi) u32;
extern "kernel32" fn GetFileAttributesW(lpFileName: [*:0]const u16) callconv(.winapi) u32;
extern "kernel32" fn GetEnvironmentVariableW(lpName: [*:0]const u16, lpBuffer: ?[*]u16, nSize: u32) callconv(.winapi) u32;
extern "kernel32" fn GetEnvironmentStringsW() callconv(.winapi) ?[*]u16;
extern "kernel32" fn FreeEnvironmentStringsW(penv: [*]u16) callconv(.winapi) i32;
extern "kernel32" fn WideCharToMultiByte(cp: u32, flags: u32, src: [*]const u16, src_len: i32, dst: ?[*]u8, dst_len: i32, def: ?*anyopaque, used: ?*i32) callconv(.winapi) i32;
extern "kernel32" fn MultiByteToWideChar(cp: u32, flags: u32, src: [*]const u8, src_len: i32, dst: ?[*]u16, dst_len: i32) callconv(.winapi) i32;
extern "kernel32" fn CreateFileW(name: [*:0]const u16, access: u32, share: u32, sa: ?*anyopaque, disp: u32, flags: u32, tmpl: ?HANDLE) callconv(.winapi) HANDLE;
extern "kernel32" fn WaitNamedPipeW(name: [*:0]const u16, timeout: u32) callconv(.winapi) i32;
extern "kernel32" fn ReadFile(h: HANDLE, buf: [*]u8, n: u32, got: *u32, ov: ?*OVERLAPPED) callconv(.winapi) i32;
extern "kernel32" fn WriteFile(h: HANDLE, buf: [*]const u8, n: u32, sent: *u32, ov: ?*OVERLAPPED) callconv(.winapi) i32;
extern "kernel32" fn GetOverlappedResult(h: HANDLE, ov: *OVERLAPPED, transferred: *u32, bWait: i32) callconv(.winapi) i32;
extern "kernel32" fn CancelIoEx(h: HANDLE, ov: ?*OVERLAPPED) callconv(.winapi) i32;
extern "kernel32" fn CreateEventW(sa: ?*anyopaque, manual_reset: i32, initial_state: i32, name: ?[*:0]const u16) callconv(.winapi) ?HANDLE;
extern "kernel32" fn SetEvent(h: HANDLE) callconv(.winapi) i32;
extern "kernel32" fn CreateMutexW(sa: ?*anyopaque, initial_owner: i32, name: ?[*:0]const u16) callconv(.winapi) ?HANDLE;
extern "kernel32" fn ReleaseMutex(h: HANDLE) callconv(.winapi) i32;
extern "kernel32" fn CreateThread(sa: ?*anyopaque, stack_size: usize, start: *const fn (?*anyopaque) callconv(.winapi) u32, param: ?*anyopaque, flags: u32, tid: ?*u32) callconv(.winapi) ?HANDLE;
extern "kernel32" fn InitializeCriticalSection(cs: *CRITICAL_SECTION) callconv(.winapi) void;
extern "kernel32" fn EnterCriticalSection(cs: *CRITICAL_SECTION) callconv(.winapi) void;
extern "kernel32" fn LeaveCriticalSection(cs: *CRITICAL_SECTION) callconv(.winapi) void;
pub extern "kernel32" fn CloseHandle(h: HANDLE) callconv(.winapi) i32;
extern "kernel32" fn GetLastError() callconv(.winapi) u32;
extern "kernel32" fn CreateProcessW(app: ?[*:0]const u16, cmd: ?[*]u16, pa: ?*anyopaque, ta: ?*anyopaque, inherit: i32, flags: u32, env: ?*anyopaque, cwd: ?[*:0]const u16, si: *STARTUPINFOW, pi: *PROCESS_INFORMATION) callconv(.winapi) i32;
extern "kernel32" fn WaitForSingleObject(h: HANDLE, ms: u32) callconv(.winapi) u32;
extern "kernel32" fn Sleep(ms: u32) callconv(.winapi) void;
extern "kernel32" fn GetCurrentProcessId() callconv(.winapi) u32;
extern "kernel32" fn QueryPerformanceCounter(counter: *i64) callconv(.winapi) i32;
extern "kernel32" fn QueryPerformanceFrequency(freq: *i64) callconv(.winapi) i32;

// Zero-advapi32 ntdll security verification (ntdll is always mapped in every Windows process).
extern "ntdll" fn NtQuerySecurityObject(handle: HANDLE, sec_info: u32, sd: ?[*]u8, len: u32, needed: *u32) callconv(.winapi) i32;
extern "ntdll" fn RtlGetOwnerSecurityDescriptor(sd: [*]const u8, owner: *?*const anyopaque, defaulted: *u8) callconv(.winapi) i32;
extern "ntdll" fn NtOpenProcessToken(process: HANDLE, access: u32, token: *?HANDLE) callconv(.winapi) i32;
extern "ntdll" fn NtQueryInformationToken(token: HANDLE, class: u32, info: ?[*]u8, len: u32, ret_len: *u32) callconv(.winapi) i32;
extern "ntdll" fn RtlEqualSid(sid1: *const anyopaque, sid2: *const anyopaque) callconv(.winapi) u8;

fn wlen(p: [*]const u16) usize {
    var n: usize = 0;
    while (p[n] != 0) n += 1;
    return n;
}

fn utf16ToUtf8(src: []const u16) []u8 {
    if (src.len == 0) return &.{};
    const need = WideCharToMultiByte(CP_UTF8, 0, src.ptr, @intCast(src.len), null, 0, null, null);
    if (need <= 0) return &.{};
    const buf = common.osAlloc(@intCast(need));
    const got = WideCharToMultiByte(CP_UTF8, 0, src.ptr, @intCast(src.len), buf.ptr, need, null, null);
    if (got <= 0) return &.{};
    return buf[0..@intCast(got)];
}

fn utf8ToUtf16Z(src: []const u8, dst: []u16) ?usize {
    if (src.len == 0) {
        if (dst.len == 0) return null;
        dst[0] = 0;
        return 0;
    }
    const got = MultiByteToWideChar(CP_UTF8, 0, src.ptr, @intCast(src.len), dst.ptr, @intCast(dst.len - 1));
    if (got <= 0) return null;
    dst[@intCast(got)] = 0;
    return @intCast(got);
}

fn utf8ToUtf16AllocZ(src: []const u8) ?[:0]u16 {
    const need: usize = if (src.len == 0) 0 else blk: {
        const n = MultiByteToWideChar(CP_UTF8, 0, src.ptr, @intCast(src.len), null, 0);
        if (n <= 0) return null;
        break :blk @intCast(n);
    };
    const raw = common.osAlloc((need + 1) * 2);
    const wbuf: [*]u16 = @ptrCast(@alignCast(raw.ptr));
    if (need > 0) {
        const got = MultiByteToWideChar(CP_UTF8, 0, src.ptr, @intCast(src.len), wbuf, @intCast(need));
        if (got <= 0) {
            common.osFree(raw);
            return null;
        }
    }
    wbuf[need] = 0;
    return wbuf[0..need :0];
}

fn freeUtf16Z(s: [:0]u16) void {
    const p: [*]u8 = @ptrCast(s.ptr);
    common.osFree(p[0 .. (s.len + 1) * 2]);
}

pub fn nowNs() i64 {
    var cnt: i64 = 0;
    var freq: i64 = 1;
    _ = QueryPerformanceCounter(&cnt);
    _ = QueryPerformanceFrequency(&freq);
    if (freq <= 0) return 0;
    return @intCast(@divTrunc(@as(i128, cnt) * 1_000_000_000, freq));
}

pub fn sleepMs(ms: u32) void {
    Sleep(ms);
}

pub fn getPid() u32 {
    return GetCurrentProcessId();
}

pub fn isHandleRedirected(std_id: u32) bool {
    const h = GetStdHandle(std_id) orelse return false;
    if (h == INVALID_HANDLE_VALUE) return false;
    const ft = GetFileType(h);
    if (ft == FILE_TYPE_UNKNOWN) return false;
    if (ft != FILE_TYPE_CHAR) return true;
    var mode: u32 = 0;
    return GetConsoleMode(h, &mode) == 0;
}

pub fn isStdinRedirected() bool {
    return isHandleRedirected(STD_INPUT_HANDLE);
}

pub fn ensureUtf8ConsoleOutput() void {
    if (!(isHandleRedirected(STD_OUTPUT_HANDLE) and isHandleRedirected(STD_ERROR_HANDLE))) {
        if (GetConsoleOutputCP() != CP_UTF8) {
            _ = SetConsoleOutputCP(CP_UTF8);
        }
    }
}

pub fn writeHandle(std_id: u32, data: []const u8) void {
    if (data.len == 0) return;
    const h = GetStdHandle(std_id) orelse return;
    if (h == INVALID_HANDLE_VALUE) return;
    var off: usize = 0;
    while (off < data.len) {
        var sent: u32 = 0;
        const chunk: u32 = @intCast(@min(data.len - off, 65536));
        if (WriteFile(h, data.ptr + off, chunk, &sent, null) == 0 or sent == 0) break;
        off += sent;
    }
}

pub fn writeStdout(data: []const u8) void {
    writeHandle(STD_OUTPUT_HANDLE, data);
}

pub fn writeStderr(data: []const u8) void {
    writeHandle(STD_ERROR_HANDLE, data);
}

pub fn readAllStdin() []u8 {
    const h = GetStdHandle(STD_INPUT_HANDLE) orelse return &.{};
    if (h == INVALID_HANDLE_VALUE) return &.{};
    var out = Buf{};
    var tmp: [16384]u8 = undefined;
    while (true) {
        var got: u32 = 0;
        if (ReadFile(h, &tmp, tmp.len, &got, null) == 0 or got == 0) break;
        out.bytes(tmp[0..got]);
    }
    const s = out.slice();
    // Strip UTF-8 BOM (EF BB BF) to match F# readAllStdin().
    if (s.len >= 3 and s[0] == 0xEF and s[1] == 0xBB and s[2] == 0xBF) {
        return out.data[3..out.len];
    }
    return out.data[0..out.len];
}

pub fn getEnvUtf8(name: []const u8) ?[]u8 {
    var wname: [128]u16 = undefined;
    _ = utf8ToUtf16Z(name, &wname) orelse return null;
    const n = GetEnvironmentVariableW(@ptrCast(&wname), null, 0);
    if (n == 0) return null;
    const wbuf = common.osAlloc(n * 2);
    defer common.osFree(wbuf);
    const wptr: [*]u16 = @ptrCast(@alignCast(wbuf.ptr));
    const got = GetEnvironmentVariableW(@ptrCast(&wname), wptr, n);
    if (got == 0) return null;
    return utf16ToUtf8(wptr[0..got]);
}

pub fn hasEnv(name: []const u8) bool {
    var wname: [128]u16 = undefined;
    _ = utf8ToUtf16Z(name, &wname) orelse return false;
    var tmp: [2]u16 = undefined;
    return GetEnvironmentVariableW(@ptrCast(&wname), &tmp, 2) > 0;
}

pub fn getFullPath(path: []const u8) ?[]u8 {
    const wsrc = utf8ToUtf16AllocZ(path) orelse return null;
    defer freeUtf16Z(wsrc);
    const need = GetFullPathNameW(wsrc.ptr, 0, @ptrCast(@constCast(&[_]u16{0})), null);
    if (need == 0) return null;
    const raw = common.osAlloc((need + 1) * 2);
    defer common.osFree(raw);
    const wbuf: [*]u16 = @ptrCast(@alignCast(raw.ptr));
    const got = GetFullPathNameW(wsrc.ptr, need + 1, wbuf, null);
    if (got == 0) return null;
    return utf16ToUtf8(wbuf[0..got]);
}

pub fn fileExists(path: []const u8) bool {
    const wsrc = utf8ToUtf16AllocZ(path) orelse return false;
    defer freeUtf16Z(wsrc);
    const attrs = GetFileAttributesW(wsrc.ptr);
    if (attrs == INVALID_FILE_ATTRIBUTES) return false;
    return (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

pub fn dirExists(path: []const u8) bool {
    const wsrc = utf8ToUtf16AllocZ(path) orelse return false;
    defer freeUtf16Z(wsrc);
    const attrs = GetFileAttributesW(wsrc.ptr);
    if (attrs == INVALID_FILE_ATTRIBUTES) return false;
    return (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
}

pub fn getCwdUtf8() []u8 {
    const cwd_len = GetCurrentDirectoryW(0, null);
    if (cwd_len == 0) return &.{};
    const wbuf = common.osAlloc((cwd_len + 1) * 2);
    defer common.osFree(wbuf);
    const wptr: [*]u16 = @ptrCast(@alignCast(wbuf.ptr));
    const got = GetCurrentDirectoryW(cwd_len + 1, wptr);
    return utf16ToUtf8(wptr[0..got]);
}

pub fn writeCwd(req: *Buf) void {
    const u = getCwdUtf8();
    req.str(u);
    common.osFree(u);
}

fn appendUtf16AsStr(req: *Buf, src: []const u16, scratch: []u8) void {
    if (src.len == 0) {
        req.varU32(0);
        return;
    }
    const need = WideCharToMultiByte(CP_UTF8, 0, src.ptr, @intCast(src.len), null, 0, null, null);
    if (need <= 0) {
        req.varU32(0);
        return;
    }
    const ulen: usize = @intCast(need);
    if (ulen <= scratch.len) {
        const got = WideCharToMultiByte(CP_UTF8, 0, src.ptr, @intCast(src.len), scratch.ptr, need, null, null);
        if (got <= 0) {
            req.varU32(0);
            return;
        }
        req.varU32(@intCast(got));
        req.bytes(scratch[0..@intCast(got)]);
    } else {
        const encoded = utf16ToUtf8(src);
        defer common.osFree(encoded);
        req.str(encoded);
    }
}

pub fn writeEnv(req: *Buf) void {
    const block = GetEnvironmentStringsW() orelse {
        req.i32Le(0);
        return;
    };
    defer _ = FreeEnvironmentStringsW(block);
    var scratch: [2048]u8 = undefined;

    var count: i32 = 0;
    var p: usize = 0;
    while (block[p] != 0) {
        const entry_len = wlen(block + p);
        var eq: usize = 0;
        while (eq < entry_len and block[p + eq] != '=') eq += 1;
        if (eq > 0 and eq < entry_len) count += 1;
        p += entry_len + 1;
    }

    req.i32Le(count);
    p = 0;
    while (block[p] != 0) {
        const entry_len = wlen(block + p);
        var eq: usize = 0;
        while (eq < entry_len and block[p + eq] != '=') eq += 1;
        if (eq > 0 and eq < entry_len) {
            appendUtf16AsStr(req, block[p .. p + eq], &scratch);
            appendUtf16AsStr(req, block[p + eq + 1 .. p + entry_len], &scratch);
        }
        p += entry_len + 1;
    }
}

pub fn isDriveRelativePath(s: []const u8) bool {
    if (s.len < 2) return false;
    const c0 = s[0];
    const is_alpha = (c0 >= 'a' and c0 <= 'z') or (c0 >= 'A' and c0 <= 'Z');
    if (!is_alpha or s[1] != ':') return false;
    if (s.len == 2) return true;
    return s[2] != '\\' and s[2] != '/';
}

pub fn isAbsolutePath(s: []const u8) bool {
    if (s.len >= 2) {
        const c0 = s[0];
        if ((c0 == '\\' or c0 == '/') and s[1] == c0) return true;
    }
    if (s.len >= 3) {
        const c0 = s[0];
        const is_alpha = (c0 >= 'a' and c0 <= 'z') or (c0 >= 'A' and c0 <= 'Z');
        if (is_alpha and s[1] == ':' and (s[2] == '\\' or s[2] == '/')) return true;
    }
    return false;
}

pub fn isRootRelativePath(s: []const u8) bool {
    return s.len > 0 and (s[0] == '\\' or s[0] == '/') and !isAbsolutePath(s);
}

pub fn parseArgs() [][]const u8 {
    const cmd_z = GetCommandLineW();
    const cmd_len = wlen(cmd_z);
    const cmd_utf8 = utf16ToUtf8(cmd_z[0..cmd_len]);
    var list_buf = Buf{};
    var argc: usize = 0;
    var i: usize = 0;
    var first = true;
    while (i < cmd_utf8.len) {
        while (i < cmd_utf8.len and (cmd_utf8[i] == ' ' or cmd_utf8[i] == '\t')) i += 1;
        if (i >= cmd_utf8.len) break;
        var arg = Buf{};
        var in_quotes = false;
        while (i < cmd_utf8.len) {
            const c = cmd_utf8[i];
            if (!in_quotes and (c == ' ' or c == '\t')) break;
            if (c == '\\') {
                var bs: usize = 0;
                while (i < cmd_utf8.len and cmd_utf8[i] == '\\') {
                    bs += 1;
                    i += 1;
                }
                if (i < cmd_utf8.len and cmd_utf8[i] == '"') {
                    for (0..bs / 2) |_| arg.u8Val('\\');
                    if (bs % 2 == 1) {
                        arg.u8Val('"');
                        i += 1;
                    } else {
                        in_quotes = !in_quotes;
                        i += 1;
                    }
                } else {
                    for (0..bs) |_| arg.u8Val('\\');
                }
            } else if (c == '"') {
                if (in_quotes and i + 1 < cmd_utf8.len and cmd_utf8[i + 1] == '"') {
                    arg.u8Val('"');
                    i += 2;
                } else {
                    in_quotes = !in_quotes;
                    i += 1;
                }
            } else {
                arg.u8Val(c);
                i += 1;
            }
        }
        if (first) {
            first = false;
            arg.deinit();
        } else {
            const s = arg.slice();
            list_buf.ensure(@sizeOf([]const u8));
            const slot: *[]const u8 = @ptrCast(@alignCast(list_buf.data.ptr + list_buf.len));
            slot.* = s;
            list_buf.len += @sizeOf([]const u8);
            argc += 1;
        }
    }
    if (argc == 0) return &.{};
    const ptr: [*][]const u8 = @ptrCast(@alignCast(list_buf.data.ptr));
    return ptr[0..argc];
}

pub fn getExeDirectoryUtf8() ?[]u8 {
    var wexe: [32768]u16 = undefined;
    const elen = GetModuleFileNameW(null, &wexe, wexe.len);
    if (elen == 0 or elen >= wexe.len) return null;
    var sep: usize = elen;
    while (sep > 0) : (sep -= 1) {
        if (wexe[sep - 1] == '\\' or wexe[sep - 1] == '/') break;
    }
    return utf16ToUtf8(wexe[0..sep]);
}

pub fn findDaemonBinary() ?[]u8 {
    if (getEnvUtf8("FSIOND_PATH")) |env_path| {
        if (env_path.len > 0) return env_path;
        common.osFree(env_path);
    }
    const dir = getExeDirectoryUtf8() orelse return null;
    defer common.osFree(dir);
    var b = Buf{};
    b.bytes(dir);
    b.bytes("fsiond.exe");
    const candidate = b.slice();
    if (fileExists(candidate)) {
        return b.data[0..b.len];
    }
    b.deinit();
    return null;
}

fn appendQuotedWinArg(cmd: *Buf, arg: []const u8) void {
    var need_quote = arg.len == 0;
    for (arg) |c| {
        if (c == ' ' or c == '\t' or c == '"' or c == '\n' or c == '\r') {
            need_quote = true;
            break;
        }
    }
    if (!need_quote) {
        cmd.bytes(arg);
        return;
    }
    cmd.u8Val('"');
    var i: usize = 0;
    while (i < arg.len) {
        if (arg[i] == '\\') {
            var bs: usize = 0;
            while (i < arg.len and arg[i] == '\\') {
                bs += 1;
                i += 1;
            }
            if (i == arg.len or arg[i] == '"') {
                for (0..bs * 2) |_| cmd.u8Val('\\');
                if (i < arg.len and arg[i] == '"') {
                    cmd.bytes("\\\"");
                    i += 1;
                }
            } else {
                for (0..bs) |_| cmd.u8Val('\\');
            }
        } else if (arg[i] == '"') {
            cmd.bytes("\\\"");
            i += 1;
        } else {
            cmd.u8Val(arg[i]);
            i += 1;
        }
    }
    cmd.u8Val('"');
}

pub fn spawnDetachedDaemon(daemon_path: []const u8, args: []const []const u8) bool {
    var cmd = Buf{};
    defer cmd.deinit();
    appendQuotedWinArg(&cmd, daemon_path);
    for (args) |a| {
        cmd.u8Val(' ');
        appendQuotedWinArg(&cmd, a);
    }
    const wapp = utf8ToUtf16AllocZ(daemon_path) orelse return false;
    defer freeUtf16Z(wapp);
    const wcmd = utf8ToUtf16AllocZ(cmd.slice()) orelse return false;
    defer freeUtf16Z(wcmd);
    // Start fsiond with its own directory as cwd (matching Ipc.fs Path.GetDirectoryName executable),
    // so daemon process-global cwd is independent of the caller's transient working directory.
    var dir_end: usize = daemon_path.len;
    while (dir_end > 0 and daemon_path[dir_end - 1] != '\\' and daemon_path[dir_end - 1] != '/') {
        dir_end -= 1;
    }
    const wcwd_opt: ?[:0]u16 = if (dir_end > 0) utf8ToUtf16AllocZ(daemon_path[0..dir_end]) else null;
    defer if (wcwd_opt) |wc| freeUtf16Z(wc);

    var si = STARTUPINFOW{};
    // Open NUL for detached stdio so child never inherits caller pipes.
    var w_nul: [4]u16 = .{ 'N', 'U', 'L', 0 };
    const nul_h = CreateFileW(@ptrCast(&w_nul), GENERIC_READ | GENERIC_WRITE, 3, null, OPEN_EXISTING, 0, null);
    if (nul_h != INVALID_HANDLE_VALUE) {
        si.dwFlags = STARTF_USESTDHANDLES;
        si.hStdInput = nul_h;
        si.hStdOutput = nul_h;
        si.hStdError = nul_h;
    }
    defer if (nul_h != INVALID_HANDLE_VALUE) {
        _ = CloseHandle(nul_h);
    };

    var pi = PROCESS_INFORMATION{};
    const flags = CREATE_NO_WINDOW | DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP;
    const ok = CreateProcessW(wapp.ptr, wcmd.ptr, null, null, 0, flags, null, if (wcwd_opt) |wc| wc.ptr else null, &si, &pi);
    if (ok == 0) return false;
    if (pi.hProcess) |hp| _ = CloseHandle(hp);
    return true;
}

pub const AutoStartLock = struct {
    handle: ?HANDLE = null,
    acquired: bool = false,

    pub fn acquire(endpoint: []const u8, timeout_ms: u32) AutoStartLock {
        var name = Buf{};
        defer name.deinit();
        name.bytes("Local\\fsion-autostart-");
        for (endpoint) |c| name.u8Val(common.sanitizeChar(c));
        const wname = utf8ToUtf16AllocZ(name.slice()) orelse return .{};
        defer freeUtf16Z(wname);
        const h = CreateMutexW(null, 0, wname.ptr) orelse return .{};
        const rc = WaitForSingleObject(h, timeout_ms);
        const acq = (rc == WAIT_OBJECT_0 or rc == WAIT_ABANDONED);
        return .{ .handle = h, .acquired = acq };
    }

    pub fn release(self: *AutoStartLock) void {
        if (self.handle) |h| {
            if (self.acquired) _ = ReleaseMutex(h);
            _ = CloseHandle(h);
            self.handle = null;
            self.acquired = false;
        }
    }
};

fn verifyPipeOwner(pipe: HANDLE) bool {
    var sd_stack: [256]u8 align(8) = undefined;
    var sd_needed: u32 = 0;
    var sd_slice: []u8 = &sd_stack;
    var sd_heap: []u8 = &.{};
    defer if (sd_heap.len > 0) common.osFree(sd_heap);

    var st = NtQuerySecurityObject(pipe, OWNER_SECURITY_INFORMATION, sd_slice.ptr, @intCast(sd_slice.len), &sd_needed);
    if (st == STATUS_BUFFER_TOO_SMALL and sd_needed > sd_slice.len and sd_needed <= 65536) {
        sd_heap = common.osAlloc(sd_needed);
        sd_slice = sd_heap;
        st = NtQuerySecurityObject(pipe, OWNER_SECURITY_INFORMATION, sd_slice.ptr, @intCast(sd_slice.len), &sd_needed);
    }
    if (st < 0) return false;

    var pipe_owner: ?*const anyopaque = null;
    var owner_defaulted: u8 = 0;
    if (RtlGetOwnerSecurityDescriptor(sd_slice.ptr, &pipe_owner, &owner_defaulted) < 0) return false;
    const remote_sid = pipe_owner orelse return false;

    var token_opt: ?HANDLE = null;
    if (NtOpenProcessToken(CURRENT_PROCESS, TOKEN_QUERY, &token_opt) < 0) return false;
    const token = token_opt orelse return false;
    defer _ = CloseHandle(token);

    var tok_stack: [256]u8 align(8) = undefined;
    var tok_needed: u32 = 0;
    var tok_slice: []u8 = &tok_stack;
    var tok_heap: []u8 = &.{};
    defer if (tok_heap.len > 0) common.osFree(tok_heap);

    var tst = NtQueryInformationToken(token, TOKEN_INFO_OWNER, tok_slice.ptr, @intCast(tok_slice.len), &tok_needed);
    if (tst == STATUS_BUFFER_TOO_SMALL and tok_needed > tok_slice.len and tok_needed <= 65536) {
        tok_heap = common.osAlloc(tok_needed);
        tok_slice = tok_heap;
        tst = NtQueryInformationToken(token, TOKEN_INFO_OWNER, tok_slice.ptr, @intCast(tok_slice.len), &tok_needed);
    }
    if (tst < 0 or tok_needed < @sizeOf(?*const anyopaque)) return false;

    const local_owner_ptr: *const ?*const anyopaque = @ptrCast(@alignCast(tok_slice.ptr));
    const local_sid = local_owner_ptr.* orelse return false;
    return RtlEqualSid(remote_sid, local_sid) != 0;
}

pub fn formatDefaultEndpoint(fingerprint: []const u8, out: []u8) ?[]const u8 {
    var token_opt: ?HANDLE = null;
    if (NtOpenProcessToken(CURRENT_PROCESS, TOKEN_QUERY, &token_opt) < 0) return null;
    const token = token_opt orelse return null;
    defer _ = CloseHandle(token);

    var tok_stack: [256]u8 align(8) = undefined;
    var tok_needed: u32 = 0;
    var tok_slice: []u8 = &tok_stack;
    var tok_heap: []u8 = &.{};
    defer if (tok_heap.len > 0) common.osFree(tok_heap);

    var tst = NtQueryInformationToken(token, TOKEN_INFO_OWNER, tok_slice.ptr, @intCast(tok_slice.len), &tok_needed);
    if (tst == STATUS_BUFFER_TOO_SMALL and tok_needed > tok_slice.len and tok_needed <= 65536) {
        tok_heap = common.osAlloc(tok_needed);
        tok_slice = tok_heap;
        tst = NtQueryInformationToken(token, TOKEN_INFO_OWNER, tok_slice.ptr, @intCast(tok_slice.len), &tok_needed);
    }
    if (tst < 0 or tok_needed < @sizeOf(?*const anyopaque)) return null;

    const local_owner_ptr: *const ?[*]const u8 = @ptrCast(@alignCast(tok_slice.ptr));
    const sid = local_owner_ptr.* orelse return null;
    const rev: u64 = sid[0];
    const sub_count: usize = sid[1];
    if (sub_count > 15) return null;
    var auth: u64 = 0;
    for (0..6) |bi| {
        auth = (auth << 8) | @as(u64, sid[2 + bi]);
    }

    var pos: usize = 0;
    const appendSlice = struct {
        fn run(dst: []u8, p: *usize, s: []const u8) bool {
            if (p.* + s.len > dst.len) return false;
            @memcpy(dst[p.* .. p.* + s.len], s);
            p.* += s.len;
            return true;
        }
    }.run;

    var num_buf: [24]u8 = undefined;
    if (!appendSlice(out, &pos, "fsion-S-")) return null;
    if (!appendSlice(out, &pos, common.formatU64(rev, &num_buf))) return null;
    if (!appendSlice(out, &pos, "-")) return null;
    if (!appendSlice(out, &pos, common.formatU64(auth, &num_buf))) return null;
    for (0..sub_count) |si| {
        const off = 8 + si * 4;
        const sub = std.mem.readInt(u32, sid[off..][0..4], .little);
        if (!appendSlice(out, &pos, "-")) return null;
        if (!appendSlice(out, &pos, common.formatU64(sub, &num_buf))) return null;
    }
    if (!appendSlice(out, &pos, "-")) return null;
    if (!appendSlice(out, &pos, fingerprint)) return null;
    return out[0..pos];
}

pub fn connectEndpointOnce(endpoint: []const u8) ConnectResult {
    var path_utf8: [540]u8 = undefined;
    const pfx = "\\\\.\\pipe\\";
    if (pfx.len + endpoint.len >= path_utf8.len) return .not_found;
    @memcpy(path_utf8[0..pfx.len], pfx);
    @memcpy(path_utf8[pfx.len .. pfx.len + endpoint.len], endpoint);
    var wpath: [540]u16 = undefined;
    _ = utf8ToUtf16Z(path_utf8[0 .. pfx.len + endpoint.len], &wpath) orelse return .not_found;

    var attempt: usize = 0;
    while (attempt < 3) : (attempt += 1) {
        const h = CreateFileW(
            @ptrCast(&wpath),
            GENERIC_READ | GENERIC_WRITE | READ_CONTROL,
            0,
            null,
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
            null,
        );
        if (h != INVALID_HANDLE_VALUE) {
            if (!verifyPipeOwner(h)) {
                _ = CloseHandle(h);
                return .security_rejected;
            }
            return .{ .connected = h };
        }
        if (GetLastError() == ERROR_PIPE_BUSY) {
            _ = WaitNamedPipeW(@ptrCast(&wpath), 50);
            continue;
        }
        return .not_found;
    }
    return .not_found;
}

pub fn connectEndpointWithTimeout(endpoint: []const u8, timeout_ms: u32) ConnectResult {
    const start_ns = nowNs();
    const deadline_ns = start_ns + @as(i64, timeout_ms) * 1_000_000;
    while (true) {
        const res = connectEndpointOnce(endpoint);
        switch (res) {
            .connected, .security_rejected => return res,
            .not_found => {},
        }
        if (nowNs() >= deadline_ns) return .not_found;
        Sleep(15);
    }
}

pub fn createManualEvent() ?HANDLE {
    return CreateEventW(null, 1, 0, null);
}

pub fn createAutoEvent() ?HANDLE {
    return CreateEventW(null, 0, 0, null);
}

pub fn writeAllPipe(h: HANDLE, ev: HANDLE, data: []const u8) bool {
    var off: usize = 0;
    while (off < data.len) {
        var ov = OVERLAPPED{ .hEvent = ev };
        var sent: u32 = 0;
        const chunk: u32 = @intCast(@min(data.len - off, 65536));
        const ok = WriteFile(h, data.ptr + off, chunk, &sent, &ov);
        if (ok == 0) {
            if (GetLastError() != ERROR_IO_PENDING) return false;
            if (GetOverlappedResult(h, &ov, &sent, 1) == 0) return false;
        }
        if (sent == 0) return false;
        off += sent;
    }
    return true;
}

pub const ReadStatus = enum { ok, eof, timed_out };

pub fn readExactPipe(h: HANDLE, ev: HANDLE, dst: []u8, deadline_ns: ?i64) ReadStatus {
    var off: usize = 0;
    while (off < dst.len) {
        var ov = OVERLAPPED{ .hEvent = ev };
        var got: u32 = 0;
        const chunk: u32 = @intCast(@min(dst.len - off, 65536));
        const ok = ReadFile(h, dst.ptr + off, chunk, &got, &ov);
        if (ok == 0) {
            if (GetLastError() != ERROR_IO_PENDING) return .eof;
            if (deadline_ns) |dl| {
                const rem_ns = dl - nowNs();
                if (rem_ns <= 0) {
                    _ = CancelIoEx(h, &ov);
                    _ = GetOverlappedResult(h, &ov, &got, 1);
                    return .timed_out;
                }
                const wait_ms: u32 = @intCast(@min(@divTrunc(rem_ns + 999_999, 1_000_000), 0x7FFFFFFF));
                const w = WaitForSingleObject(ev, wait_ms);
                if (w == WAIT_TIMEOUT) {
                    _ = CancelIoEx(h, &ov);
                    _ = GetOverlappedResult(h, &ov, &got, 1);
                    return .timed_out;
                }
                if (w != WAIT_OBJECT_0) return .eof;
                if (GetOverlappedResult(h, &ov, &got, 0) == 0) return .eof;
            } else {
                if (GetOverlappedResult(h, &ov, &got, 1) == 0) return .eof;
            }
        }
        if (got == 0) return .eof;
        off += got;
    }
    return .ok;
}

pub fn readFramePipe(h: HANDLE, ev: HANDLE, out_buf: *[]u8, deadline_ns: ?i64) ReadStatus {
    var hdr: [4]u8 = undefined;
    const hst = readExactPipe(h, ev, &hdr, deadline_ns);
    if (hst != .ok) return hst;
    const plen = std.mem.readInt(i32, &hdr, .little);
    if (plen <= 0 or plen > common.MAX_FRAME_LENGTH) return .eof;
    const ulen: usize = @intCast(plen);
    if (out_buf.len < ulen) {
        if (out_buf.len > 0) common.osFree(out_buf.*);
        out_buf.* = common.osAlloc(ulen);
    }
    return readExactPipe(h, ev, out_buf.*[0..ulen], deadline_ns);
}

pub fn readStdinSome(dst: []u8) usize {
    const h = GetStdHandle(STD_INPUT_HANDLE) orelse return 0;
    if (h == INVALID_HANDLE_VALUE) return 0;
    var got: u32 = 0;
    if (ReadFile(h, dst.ptr, @intCast(dst.len), &got, null) == 0) return 0;
    return got;
}

pub const StdinWorker = struct {
    pipe: HANDLE,
    write_ev: HANDLE,
    wake_ev: HANDLE,
    cs: CRITICAL_SECTION,
    queue: [64]usize,
    head: usize,
    tail: usize,
    count: usize,
    started: bool,
    stopped: bool,

    pub fn init(pipe: HANDLE, write_ev: HANDLE, wake_ev: HANDLE) StdinWorker {
        var w = StdinWorker{
            .pipe = pipe,
            .write_ev = write_ev,
            .wake_ev = wake_ev,
            .cs = .{},
            .queue = @splat(0),
            .head = 0,
            .tail = 0,
            .count = 0,
            .started = false,
            .stopped = false,
        };
        InitializeCriticalSection(&w.cs);
        return w;
    }

    fn workerProc(param: ?*anyopaque) callconv(.winapi) u32 {
        const self: *StdinWorker = @ptrCast(@alignCast(param orelse return 0));
        while (true) {
            var max_bytes: usize = 0;
            var has_item = false;
            var is_stopped = false;
            EnterCriticalSection(&self.cs);
            is_stopped = self.stopped;
            if (!is_stopped and self.count > 0) {
                max_bytes = self.queue[self.head];
                self.head = (self.head + 1) % self.queue.len;
                self.count -= 1;
                has_item = true;
            }
            LeaveCriticalSection(&self.cs);

            if (is_stopped) return 0;
            if (!has_item) {
                _ = WaitForSingleObject(self.wake_ev, INFINITE);
                continue;
            }

            const tmp = common.osAlloc(max_bytes);
            const got = readStdinSome(tmp);
            EnterCriticalSection(&self.cs);
            is_stopped = self.stopped;
            LeaveCriticalSection(&self.cs);
            if (is_stopped) {
                common.osFree(tmp);
                return 0;
            }

            var chunk = protocol.buildStdinChunkFrame(tmp[0..got], got == 0);
            const ok = writeAllPipe(self.pipe, self.write_ev, chunk.slice());
            chunk.deinit();
            common.osFree(tmp);
            if (!ok) return 0;
        }
    }

    pub fn enqueue(self: *StdinWorker, max_bytes: usize) bool {
        EnterCriticalSection(&self.cs);
        const need_start = !self.started;
        if (self.count < self.queue.len) {
            self.queue[self.tail] = max_bytes;
            self.tail = (self.tail + 1) % self.queue.len;
            self.count += 1;
        }
        if (need_start) self.started = true;
        LeaveCriticalSection(&self.cs);

        if (need_start) {
            const th = CreateThread(null, 0, workerProc, self, 0, null) orelse return false;
            _ = CloseHandle(th);
        }
        _ = SetEvent(self.wake_ev);
        return true;
    }

    pub fn stop(self: *StdinWorker) void {
        EnterCriticalSection(&self.cs);
        self.stopped = true;
        LeaveCriticalSection(&self.cs);
        _ = SetEvent(self.wake_ev);
    }
};
