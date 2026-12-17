const std = @import("std");
const build_info = @import("build_info");
const common = @import("common.zig");
const cli = @import("cli.zig");
const protocol = @import("protocol.zig");
const win = if (common.is_windows) @import("win32.zig") else struct {};
const posix = if (!common.is_windows) @import("posix.zig") else struct {};
const wtransport = if (common.is_windows) @import("wintransport.zig") else struct {};
const ptransport = if (!common.is_windows) @import("posixtransport.zig") else struct {};

pub const is_windows = common.is_windows;
const Buf = common.Buf;
pub const RawConn = if (is_windows) win.HANDLE else i32;
pub const Conn = if (is_windows) wtransport.Connection else ptransport.Connection;
pub const StdinFeed = if (is_windows) wtransport.StdinPump else ptransport.StdinPending;
pub const EnvSlice = if (is_windows) void else [:null]const ?[*:0]const u8;

pub fn nowNs() i64 {
    return if (is_windows) win.nowNs() else posix.nowNs();
}

pub fn sleepMs(ms: u32) void {
    if (is_windows) win.sleepMs(ms) else posix.sleepMs(ms);
}

pub fn writeStdout(s: []const u8) void {
    if (is_windows) win.writeStdout(s) else posix.writeStdout(s);
}

pub fn writeStderr(s: []const u8) void {
    if (is_windows) win.writeStderr(s) else posix.writeStderr(s);
}

pub fn closeRaw(c: RawConn) void {
    if (is_windows) _ = win.CloseHandle(c) else posix.closeFd(c);
}

pub fn adoptConn(raw: RawConn) ?Conn {
    if (is_windows) return wtransport.Connection.init(raw);
    return ptransport.Connection.init(raw);
}

pub fn getEnvVal(env_block: EnvSlice, name: []const u8) ?[]u8 {
    if (is_windows) {
        return win.getEnvUtf8(name);
    } else {
        const v = posix.getEnvNonEmpty(env_block, name) orelse return null;
        return common.dupBytes(v);
    }
}

pub fn hasEnv(env_block: EnvSlice, name: []const u8) bool {
    return if (is_windows) win.hasEnv(name) else posix.hasEnv(env_block, name);
}

pub fn fileExists(path: []const u8) bool {
    return if (is_windows) win.fileExists(path) else posix.fileExists(path);
}

pub fn readFileAlloc(path: []const u8, max_bytes: usize) ?[]u8 {
    return if (is_windows) win.readFileAlloc(path, max_bytes) else posix.readFileAlloc(path, max_bytes);
}

pub fn dirExists(path: []const u8) bool {
    return if (is_windows) win.dirExists(path) else posix.dirExists(path);
}

pub fn isAbsolutePath(path: []const u8) bool {
    return if (is_windows) win.isAbsolutePath(path) else posix.isAbsolutePath(path);
}

pub fn getFullPath(path: []const u8) ?[]u8 {
    return if (is_windows) win.getFullPath(path) else posix.getFullPath(path);
}

pub fn resolvePathFrom(base_dir: []const u8, raw: []const u8) ?[]u8 {
    const direct = isAbsolutePath(raw) or
        (is_windows and (win.isDriveRelativePath(raw) or win.isRootRelativePath(raw)));
    if (base_dir.len == 0 or direct) {
        return getFullPath(raw);
    }
    var joined = Buf{};
    defer joined.deinit();
    joined.bytes(base_dir);
    const last = base_dir[base_dir.len - 1];
    if (last != '/' and last != '\\') joined.u8Val(if (is_windows) '\\' else '/');
    joined.bytes(raw);
    return getFullPath(joined.slice());
}

pub fn resolveIdleTtl(env_block: EnvSlice, options: cli.Options) f64 {
    if (options.idle_ttl_minutes) |v| return v;
    if (getEnvVal(env_block, "FSION_IDLE_TTL_MINUTES")) |raw| {
        defer common.osFree(raw);
        if (common.parseF64(raw)) |v| {
            if (common.isValidTtlMinutes(v)) return common.clampTtlMinutes(v);
        }
    }
    return common.DEFAULT_IDLE_TTL_MINUTES;
}

pub fn resolveSessionTtl(env_block: EnvSlice, options: cli.Options) f64 {
    if (options.session_ttl_minutes) |v| return v;
    if (getEnvVal(env_block, "FSION_SESSION_TTL_MINUTES")) |raw| {
        defer common.osFree(raw);
        if (common.parseF64(raw)) |v| {
            if (common.isValidTtlMinutes(v)) return common.clampTtlMinutes(v);
        }
    }
    return common.DEFAULT_SESSION_TTL_MINUTES;
}

pub fn resolvePoolSize(env_block: EnvSlice, options: cli.Options) i32 {
    if (options.pool_size) |v| return v;
    if (getEnvVal(env_block, "FSION_POOL_SIZE")) |raw| {
        defer common.osFree(raw);
        if (common.parseI32(raw)) |v| {
            if (v >= 0) return v;
        }
    }
    return common.DEFAULT_POOL_SIZE;
}

pub const PreludeResolve = union(enum) {
    ok: ?[]const u8,
    err: []const u8,
};

pub fn resolvePreludeSelection(env_block: EnvSlice, options: cli.Options, honor_no_prelude: bool) PreludeResolve {
    if (honor_no_prelude and options.no_prelude) return .{ .ok = null };
    const env_prelude: ?[]u8 = if (options.prelude_path == null) getEnvVal(env_block, "FSION_PRELUDE") else null;
    defer if (env_prelude) |raw| common.osFree(raw);
    const explicit: ?[]const u8 = options.prelude_path orelse (if (env_prelude) |raw| raw else null);
    if (explicit) |raw_path| {
        const full = getFullPath(raw_path) orelse {
            var b = Buf{};
            b.bytes("prelude file not found: ");
            b.bytes(raw_path);
            return .{ .err = b.slice() };
        };
        if (fileExists(full)) {
            return .{ .ok = full };
        }
        common.osFree(full);
        var b = Buf{};
        b.bytes("prelude file not found: ");
        b.bytes(raw_path);
        return .{ .err = b.slice() };
    }
    // On Windows, a drive-relative FSION_CONFIG_DIR (e.g. "Q:.fsion-rel") depends on per-drive cwd
    // that is not present in the environment snapshot. Resolve its prelude.fsx here into PreludePath
    // while keeping the caller's original FSION_CONFIG_DIR value untouched in the env snapshot.
    if (is_windows) {
        if (win.getEnvUtf8("FSION_CONFIG_DIR")) |cfg_dir| {
            defer common.osFree(cfg_dir);
            if (win.isDriveRelativePath(cfg_dir)) {
                if (win.getFullPath(cfg_dir)) |abs_dir| {
                    defer common.osFree(abs_dir);
                    var cand = Buf{};
                    cand.bytes(abs_dir);
                    if (abs_dir.len == 0 or (abs_dir[abs_dir.len - 1] != '\\' and abs_dir[abs_dir.len - 1] != '/')) {
                        cand.u8Val('\\');
                    }
                    cand.bytes("prelude.fsx");
                    if (fileExists(cand.slice())) {
                        return .{ .ok = cand.slice() };
                    }
                    cand.deinit();
                }
            }
        }
    }
    return .{ .ok = null };
}

pub fn resolveExplicitPrelude(env_block: EnvSlice, options: cli.Options) PreludeResolve {
    return resolvePreludeSelection(env_block, options, true);
}

pub fn resolveEndpoint(env_block: EnvSlice, options: cli.Options, out_buf: []u8) ![]const u8 {
    if (options.pipe_name) |p| {
        if (common.hasPathSep(p)) return error.InvalidPipeName;
        return p;
    }
    if (getEnvVal(env_block, "FSION_PIPE")) |ep| {
        if (common.hasPathSep(ep)) return error.InvalidPipeName;
        return ep;
    }
    const def = if (is_windows)
        win.formatDefaultEndpoint(build_info.BUILD_FINGERPRINT, out_buf)
    else
        posix.formatDefaultEndpoint(build_info.BUILD_FINGERPRINT, out_buf);
    return def orelse return error.DefaultEndpointFailed;
}

pub const ConnectOutcome = union(enum) {
    connected: RawConn,
    busy,
    not_found,
    security_rejected,
};

pub fn connectOnce(env_block: EnvSlice, endpoint: []const u8) ConnectOutcome {
    if (is_windows) {
        return switch (win.connectEndpointOnce(endpoint)) {
            .connected => |c| .{ .connected = c },
            .busy => .busy,
            .not_found => .not_found,
            .security_rejected => .security_rejected,
        };
    } else {
        return switch (posix.connectEndpointOnce(env_block, endpoint)) {
            .connected => |c| .{ .connected = c },
            .not_found => .not_found,
            .security_rejected => .security_rejected,
        };
    }
}

pub fn connectWithTimeout(env_block: EnvSlice, endpoint: []const u8, timeout_ms: u32) ConnectOutcome {
    if (is_windows) {
        return switch (win.connectEndpointWithTimeout(endpoint, timeout_ms)) {
            .connected => |c| .{ .connected = c },
            .busy => .busy,
            .not_found => .not_found,
            .security_rejected => .security_rejected,
        };
    } else {
        return switch (posix.connectEndpointWithTimeout(env_block, endpoint, timeout_ms)) {
            .connected => |c| .{ .connected = c },
            .not_found => .not_found,
            .security_rejected => .security_rejected,
        };
    }
}

pub fn securityRefusedMessage() []const u8 {
    return if (is_windows)
        "refused to connect to endpoint with untrusted owner"
    else
        "refused to connect to unsafe POSIX socket directory";
}

pub fn spawnDaemon(
    env_block: EnvSlice,
    idle_ttl: ?f64,
    session_ttl: ?f64,
    options: cli.Options,
    prelude_path: ?[]const u8,
    endpoint: []const u8,
) !void {
    const daemon_path = (if (is_windows) win.findDaemonBinary() else posix.findDaemonBinary(env_block)) orelse
        return error.DaemonNotFound;
    defer common.osFree(daemon_path);

    var args_arr: [16][]const u8 = undefined;
    var argc: usize = 0;

    args_arr[argc] = "--endpoint";
    argc += 1;
    args_arr[argc] = endpoint;
    argc += 1;

    var idle_buf = Buf{};
    defer idle_buf.deinit();
    if (idle_ttl) |m| {
        idle_buf.appendFloatCompact(m);
        args_arr[argc] = "--idle-ttl";
        argc += 1;
        args_arr[argc] = idle_buf.slice();
        argc += 1;
    } else {
        args_arr[argc] = "--oneshot";
        argc += 1;
    }

    var sess_buf = Buf{};
    defer sess_buf.deinit();
    if (session_ttl) |m| {
        sess_buf.appendFloatCompact(m);
        args_arr[argc] = "--session-ttl";
        argc += 1;
        args_arr[argc] = sess_buf.slice();
        argc += 1;
    }

    var pool_buf = Buf{};
    defer pool_buf.deinit();
    const pool_sz: i32 = if (idle_ttl == null) 1 else resolvePoolSize(env_block, options);
    pool_buf.appendI64(pool_sz);
    args_arr[argc] = "--pool-size";
    argc += 1;
    args_arr[argc] = pool_buf.slice();
    argc += 1;

    if (options.no_prelude) {
        args_arr[argc] = "--no-prelude";
        argc += 1;
    } else if (prelude_path) |pp| {
        args_arr[argc] = "--prelude";
        argc += 1;
        args_arr[argc] = pp;
        argc += 1;
    } else if (!hasEnv(env_block, "FSION_CONFIG_DIR")) {
        // Let fsiond discover the default user prelude.fsx on startup if no explicit config dir override.
        // Passing neither --prelude nor --builtin-prelude lets fsiond check userPreludePath().
    } else {
        args_arr[argc] = "--builtin-prelude";
        argc += 1;
    }

    const log_env = getEnvVal(env_block, "FSIOND_LOG");
    defer if (log_env) |le| common.osFree(le);
    if (log_env) |le| {
        args_arr[argc] = "--log";
        argc += 1;
        args_arr[argc] = le;
        argc += 1;
    }

    const ok = if (is_windows)
        win.spawnDetachedDaemon(daemon_path, args_arr[0..argc])
    else
        posix.spawnDetachedDaemon(daemon_path, args_arr[0..argc], env_block);
    if (!ok) return error.SpawnFailed;
}

pub const EnsureResult = union(enum) {
    connected: RawConn,
    err: []const u8,
};

pub fn ensureDaemon(env_block: EnvSlice, options: cli.Options, prelude_path: ?[]const u8, endpoint: []const u8) EnsureResult {
    switch (connectWithTimeout(env_block, endpoint, 250)) {
        .connected => |c| return .{ .connected = c },
        .security_rejected => return .{ .err = securityRefusedMessage() },
        .busy => {
            // Endpoint already exists (ERROR_PIPE_BUSY); wait for the live daemon
            // without acquiring the autostart lease or spawning a duplicate.
            return switch (connectWithTimeout(env_block, endpoint, 30000)) {
                .connected => |c| .{ .connected = c },
                .security_rejected => .{ .err = securityRefusedMessage() },
                .busy, .not_found => .{ .err = "timed out waiting for fsiond to start" },
            };
        },
        .not_found => {},
    }

    if (is_windows) {
        var lock = win.AutoStartLock.acquire(endpoint, 30000);
        defer lock.release();
        return startUnderLease(env_block, options, prelude_path, endpoint, lock.acquired, false);
    } else {
        var lock = posix.AutoStartLock.acquire(env_block, endpoint, 30000);
        defer lock.release();
        return startUnderLease(env_block, options, prelude_path, endpoint, lock.acquired, lock.refused);
    }
}

// The lease owner re-probes, spawns, and holds the lease until the spawned
// daemon is connectable (or times out). Waiters either acquire the lease after
// the daemon is already listening (fast-connecting on the re-probe) or only
// connect without spawning if lease acquisition timed out.
fn startUnderLease(env_block: EnvSlice, options: cli.Options, prelude_path: ?[]const u8, endpoint: []const u8, acquired: bool, refused: bool) EnsureResult {
    if (refused) return .{ .err = securityRefusedMessage() };
    if (acquired) {
        switch (connectWithTimeout(env_block, endpoint, 500)) {
            .connected => |c| return .{ .connected = c },
            .security_rejected => return .{ .err = securityRefusedMessage() },
            // Pipe already exists and is busy: wait for the live daemon instead of spawning.
            .busy => {},
            .not_found => {
                spawnDaemon(env_block, resolveIdleTtl(env_block, options), resolveSessionTtl(env_block, options), options, prelude_path, endpoint) catch |e| {
                    return .{ .err = if (e == error.DaemonNotFound) "fsiond was not found next to fsion; set FSIOND_PATH" else "failed to start fsiond" };
                };
            },
        }
    }
    return switch (connectWithTimeout(env_block, endpoint, 30000)) {
        .connected => |c| .{ .connected = c },
        .security_rejected => .{ .err = securityRefusedMessage() },
        .busy, .not_found => .{ .err = "timed out waiting for fsiond to start" },
    };
}

pub const Delivery = union(enum) {
    not_delivered,
    eof_before_response,
    no_response,
    deadline_expired: i32,
    delivered: struct { resp: protocol.Response, diags: []protocol.Diagnostic },
};

pub const SendOptions = struct {
    allow_stdin: bool = true,
    live_output: bool = false,
};

pub fn sendAndReceiveImpl(conn: *Conn, frame: []const u8, timeout_ms: ?i32, options: SendOptions) Delivery {
    const deadline_ns: ?i64 = if (timeout_ms) |t| blk: {
        if (t <= 0) break :blk null;
        // Last-resort client safety net matching Program.fs: timeoutMs + 30000ms.
        const wait_ms: i64 = @as(i64, t) + 30000;
        break :blk nowNs() + wait_ms * 1_000_000;
    } else null;

    if (!conn.writeAll(frame)) return .not_delivered;

    var stdin_feed = StdinFeed{};
    defer stdin_feed.stop();
    var saw_any_frame = false;

    while (true) {
        const st = conn.readFrame(deadline_ns, &stdin_feed);
        if (st == .timed_out) return .{ .deadline_expired = timeout_ms orelse 0 };
        if (st == .eof_at_start) return if (!saw_any_frame) .eof_before_response else .no_response;
        if (st == .eof) return .no_response;
        saw_any_frame = true;

        var diags: []protocol.Diagnostic = &.{};
        const resp = protocol.parseResponse(conn.frameData(), &diags);
        switch (resp) {
            .stdout_chunk => |data| {
                if (options.live_output) writeStdout(data);
                continue;
            },
            .stderr_chunk => |data| {
                if (options.live_output) writeStderr(data);
                continue;
            },
            .stdin_read_request => |raw_max| {
                if (!options.allow_stdin) {
                    var eof_chunk = protocol.buildStdinChunkFrame(&.{}, true);
                    defer eof_chunk.deinit();
                    if (!conn.writeAll(eof_chunk.slice())) return .no_response;
                    continue;
                }
                const clamped: usize = if (raw_max <= 0) 4096 else @min(@as(usize, @intCast(raw_max)), 65536);
                if (!stdin_feed.request(clamped)) return .no_response;
            },
            .invalid => {
                protocol.freeDiagnostics(diags);
                return .no_response;
            },
            else => return .{ .delivered = .{ .resp = resp, .diags = diags } },
        }
    }
}

pub fn sendAndReceive(conn: *Conn, frame: []const u8, timeout_ms: ?i32) Delivery {
    return sendAndReceiveImpl(conn, frame, timeout_ms, .{});
}

pub fn sendAndReceiveExecute(conn: *Conn, frame: []const u8, timeout_ms: ?i32, live_output: bool) Delivery {
    return sendAndReceiveImpl(conn, frame, timeout_ms, .{ .live_output = live_output });
}

pub fn sendControlWithFallback(env_block: EnvSlice, endpoint: []const u8, is_shutdown: bool) ?struct { resp: protocol.Response, raw_buf: []u8, diags: []protocol.Diagnostic } {
    var ver: i32 = common.PROTOCOL_VERSION;
    while (ver >= 1) : (ver -= 1) {
        const raw = switch (connectWithTimeout(env_block, endpoint, 1000)) {
            .connected => |c| c,
            .busy, .not_found, .security_rejected => return null,
        };
        var conn = adoptConn(raw) orelse {
            closeRaw(raw);
            return null;
        };
        defer conn.deinit();

        var frame = if (is_shutdown) protocol.buildShutdownFrame(ver) else protocol.buildGetStatusFrame(ver);
        defer frame.deinit();

        switch (sendAndReceive(&conn, frame.slice(), null)) {
            .delivered => |d| {
                switch (d.resp) {
                    .failure => |msg| {
                        if (ver > 1 and common.containsAsciiIgnoreCase(msg, "unsupported protocol version")) {
                            protocol.freeDiagnostics(d.diags);
                            continue;
                        }
                        return .{ .resp = d.resp, .raw_buf = conn.detachFrame(), .diags = d.diags };
                    },
                    else => return .{ .resp = d.resp, .raw_buf = conn.detachFrame(), .diags = d.diags },
                }
            },
            else => return null,
        }
    }
    return null;
}

pub fn formatStatusLine(out: *Buf, s: protocol.StatusInfo) void {
    out.bytes("fsiond running (pid=");
    out.appendI64(s.pid);
    out.bytes(", endpoint=");
    out.bytes(s.endpoint);
    out.bytes(", uptimeMs=");
    out.appendI64(s.uptime_ms);
    out.bytes(", idleMs=");
    out.appendI64(s.idle_ms);
    out.bytes(", executed=");
    out.appendI64(s.executed);
    out.bytes(", warm=");
    out.bytes(if (s.warm) "True" else "False");
    if (s.target_framework.len > 0) {
        out.bytes(", protocol=");
        out.appendI64(s.protocol_version);
        out.bytes(", tfm=");
        out.bytes(s.target_framework);
        out.bytes(", build=");
        out.bytes(s.build_fingerprint);
        out.bytes(", pool=");
        out.appendI64(s.pool_size);
        out.bytes(", warmTarget=");
        out.appendI64(s.warm_target);
        out.bytes(", warmMax=");
        out.appendI64(s.warm_max);
        out.bytes(", idleTtl=");
        out.appendFloatCompact(s.idle_ttl_minutes);
        out.bytes("m, sessionTtl=");
        out.appendFloatCompact(s.session_ttl_minutes);
        out.bytes("m");
    }
    out.bytes(")");
    out.bytes(common.NEWLINE);
}

pub fn stopDaemon(env_block: EnvSlice, endpoint: []const u8) bool {
    switch (connectWithTimeout(env_block, endpoint, 250)) {
        .not_found => return true,
        .security_rejected => return false,
        .busy => {},
        .connected => |probe| closeRaw(probe),
    }
    const replied = blk: {
        const res = sendControlWithFallback(env_block, endpoint, true) orelse break :blk false;
        defer {
            protocol.freeDiagnostics(res.diags);
            if (res.raw_buf.len > 0) common.osFree(res.raw_buf);
        }
        break :blk (res.resp == .shutting_down);
    };
    if (!replied) return false;

    const deadline = nowNs() + 8_000_000_000;
    while (nowNs() < deadline) {
        switch (connectWithTimeout(env_block, endpoint, 150)) {
            .not_found => return true,
            .security_rejected => return false,
            .busy => sleepMs(100),
            .connected => |p| {
                closeRaw(p);
                sleepMs(100);
            },
        }
    }
    return false;
}

pub fn buildPingFrame(env_block: EnvSlice, prelude_path: ?[]const u8, no_prelude: bool) Buf {
    var req = Buf{};
    req.i32Le(0);
    req.i32Le(common.PROTOCOL_VERSION);
    req.u8Val(4); // Ping
    req.u8Val(if (no_prelude) 1 else 0);
    if (prelude_path) |pp| {
        req.u8Val(1);
        req.str(pp);
    } else {
        req.u8Val(0);
    }
    if (is_windows) win.writeCwd(&req) else posix.writeCwd(&req);
    if (is_windows) win.writeEnv(&req) else posix.writeEnv(env_block, &req);
    req.patchFrameLen();
    return req;
}

pub fn runWarmup(env_block: EnvSlice, options: cli.Options, prelude_path: ?[]const u8, endpoint: []const u8) u8 {
    const raw = switch (ensureDaemon(env_block, options, prelude_path, endpoint)) {
        .connected => |c| c,
        .err => |msg| {
            var b = Buf{};
            defer b.deinit();
            b.bytes("fsion: ");
            b.bytes(msg);
            b.bytes(common.NEWLINE);
            writeStderr(b.slice());
            return 1;
        },
    };
    var conn = adoptConn(raw) orelse {
        closeRaw(raw);
        var b = Buf{};
        defer b.deinit();
        b.bytes("fsion: failed to prepare the IPC connection");
        b.bytes(common.NEWLINE);
        writeStderr(b.slice());
        return 1;
    };
    defer conn.deinit();

    var frame = buildPingFrame(env_block, prelude_path, options.no_prelude);
    defer frame.deinit();

    switch (sendAndReceive(&conn, frame.slice(), null)) {
        .delivered => |d| {
            defer protocol.freeDiagnostics(d.diags);
            switch (d.resp) {
                .pong => {
                    if (sendControlWithFallback(env_block, endpoint, false)) |st| {
                        defer {
                            protocol.freeDiagnostics(st.diags);
                            if (st.raw_buf.len > 0) common.osFree(st.raw_buf);
                        }
                        if (st.resp == .status) {
                            const s = st.resp.status;
                            var out = Buf{};
                            defer out.deinit();
                            out.bytes("fsiond ready (pid=");
                            out.appendI64(s.pid);
                            out.bytes(", endpoint=");
                            out.bytes(s.endpoint);
                            out.bytes(", warm=");
                            out.bytes(if (s.warm) "True" else "False");
                            out.bytes(")");
                            out.bytes(common.NEWLINE);
                            writeStdout(out.slice());
                            return 0;
                        }
                    }
                    var out = Buf{};
                    defer out.deinit();
                    out.bytes("fsiond ready");
                    out.bytes(common.NEWLINE);
                    writeStdout(out.slice());
                    return 0;
                },
                .failure => |msg| {
                    var b = Buf{};
                    defer b.deinit();
                    b.bytes("fsion: ");
                    b.bytes(msg);
                    b.bytes(common.NEWLINE);
                    writeStderr(b.slice());
                    return 1;
                },
                else => {
                    var b = Buf{};
                    defer b.deinit();
                    b.bytes("fsion: fsiond did not answer the warmup ping");
                    b.bytes(common.NEWLINE);
                    writeStderr(b.slice());
                    return 1;
                },
            }
        },
        else => {
            var b = Buf{};
            defer b.deinit();
            b.bytes("fsion: fsiond did not answer the warmup ping");
            b.bytes(common.NEWLINE);
            writeStderr(b.slice());
            return 1;
        },
    }
}

pub fn runDaemonStart(env_block: EnvSlice, options: cli.Options, prelude_path: ?[]const u8, endpoint: []const u8) u8 {
    if (sendControlWithFallback(env_block, endpoint, false)) |st| {
        defer {
            protocol.freeDiagnostics(st.diags);
            if (st.raw_buf.len > 0) common.osFree(st.raw_buf);
        }
        if (st.resp == .status) {
            const s = st.resp.status;
            var out = Buf{};
            defer out.deinit();
            out.bytes("fsiond already running (pid=");
            out.appendI64(s.pid);
            out.bytes(", endpoint=");
            out.bytes(s.endpoint);
            out.bytes(")");
            out.bytes(common.NEWLINE);
            writeStdout(out.slice());
            return 0;
        }
    }
    const raw = switch (ensureDaemon(env_block, options, prelude_path, endpoint)) {
        .connected => |c| c,
        .err => |msg| {
            var b = Buf{};
            defer b.deinit();
            b.bytes("fsion: ");
            b.bytes(msg);
            b.bytes(common.NEWLINE);
            writeStderr(b.slice());
            return 1;
        },
    };
    closeRaw(raw);

    if (sendControlWithFallback(env_block, endpoint, false)) |st| {
        defer {
            protocol.freeDiagnostics(st.diags);
            if (st.raw_buf.len > 0) common.osFree(st.raw_buf);
        }
        if (st.resp == .status) {
            const s = st.resp.status;
            var out = Buf{};
            defer out.deinit();
            out.bytes("fsiond started (pid=");
            out.appendI64(s.pid);
            out.bytes(", endpoint=");
            out.bytes(s.endpoint);
            out.bytes(")");
            out.bytes(common.NEWLINE);
            writeStdout(out.slice());
            return 0;
        }
    }
    var out = Buf{};
    defer out.deinit();
    out.bytes("fsiond started (endpoint ");
    out.bytes(endpoint);
    out.bytes(")");
    out.bytes(common.NEWLINE);
    writeStdout(out.slice());
    return 0;
}
