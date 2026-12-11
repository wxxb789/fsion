const std = @import("std");
const build_info = @import("build_info");
const common = @import("common.zig");
const cli = @import("cli.zig");
const protocol = @import("protocol.zig");
const json = @import("json.zig");
const win = if (common.is_windows) @import("win32.zig") else struct {};
const posix = if (!common.is_windows) @import("posix.zig") else struct {};

const is_windows = common.is_windows;
const Buf = common.Buf;
const Conn = if (is_windows) win.HANDLE else i32;

const EnvSlice = if (is_windows) void else [:null]const ?[*:0]const u8;

fn nowNs() i64 {
    return if (is_windows) win.nowNs() else posix.nowNs();
}

fn sleepMs(ms: u32) void {
    if (is_windows) win.sleepMs(ms) else posix.sleepMs(ms);
}

fn writeStdout(s: []const u8) void {
    if (is_windows) win.writeStdout(s) else posix.writeStdout(s);
}

fn writeStderr(s: []const u8) void {
    if (is_windows) win.writeStderr(s) else posix.writeStderr(s);
}

fn closeConn(c: Conn) void {
    if (is_windows) _ = win.CloseHandle(c) else posix.closeFd(c);
}

fn getEnvVal(env_block: EnvSlice, name: []const u8) ?[]u8 {
    if (is_windows) {
        return win.getEnvUtf8(name);
    } else {
        const v = posix.getEnvNonEmpty(env_block, name) orelse return null;
        return common.dupBytes(v);
    }
}

fn hasEnv(env_block: EnvSlice, name: []const u8) bool {
    return if (is_windows) win.hasEnv(name) else posix.hasEnv(env_block, name);
}

fn fileExists(path: []const u8) bool {
    return if (is_windows) win.fileExists(path) else posix.fileExists(path);
}

fn dirExists(path: []const u8) bool {
    return if (is_windows) win.dirExists(path) else posix.dirExists(path);
}

fn isAbsolutePath(path: []const u8) bool {
    return if (is_windows) win.isAbsolutePath(path) else posix.isAbsolutePath(path);
}

fn getFullPath(path: []const u8) ?[]u8 {
    return if (is_windows) win.getFullPath(path) else posix.getFullPath(path);
}

fn resolvePathFrom(base_dir: []const u8, raw: []const u8) ?[]u8 {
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

fn resolveIdleTtl(env_block: EnvSlice, options: cli.Options) f64 {
    if (options.idle_ttl_minutes) |v| return v;
    if (getEnvVal(env_block, "FSION_IDLE_TTL_MINUTES")) |raw| {
        defer common.osFree(raw);
        if (common.parseF64(raw)) |v| {
            if (common.isValidTtlMinutes(v)) return common.clampTtlMinutes(v);
        }
    }
    return common.DEFAULT_IDLE_TTL_MINUTES;
}

fn resolveSessionTtl(env_block: EnvSlice, options: cli.Options) f64 {
    if (options.session_ttl_minutes) |v| return v;
    if (getEnvVal(env_block, "FSION_SESSION_TTL_MINUTES")) |raw| {
        defer common.osFree(raw);
        if (common.parseF64(raw)) |v| {
            if (common.isValidTtlMinutes(v)) return common.clampTtlMinutes(v);
        }
    }
    return common.DEFAULT_SESSION_TTL_MINUTES;
}

fn resolvePoolSize(env_block: EnvSlice, options: cli.Options) i32 {
    if (options.pool_size) |v| return v;
    if (getEnvVal(env_block, "FSION_POOL_SIZE")) |raw| {
        defer common.osFree(raw);
        if (common.parseI32(raw)) |v| {
            if (v >= 0) return v;
        }
    }
    return common.DEFAULT_POOL_SIZE;
}

const PreludeResolve = union(enum) {
    ok: ?[]const u8,
    err: []const u8,
};

fn resolvePreludeSelection(env_block: EnvSlice, options: cli.Options, honor_no_prelude: bool) PreludeResolve {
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

fn resolveExplicitPrelude(env_block: EnvSlice, options: cli.Options) PreludeResolve {
    return resolvePreludeSelection(env_block, options, true);
}
fn resolveEndpoint(env_block: EnvSlice, options: cli.Options, out_buf: []u8) ![]const u8 {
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

fn emitFailure(options: cli.Options, elapsed_ms: f64, message: []const u8) i32 {
    var msg_buf = Buf{};
    defer msg_buf.deinit();
    msg_buf.bytes("fsion: ");
    msg_buf.bytes(message);
    msg_buf.bytes(common.NEWLINE);

    if (options.json) {
        var jbuf = Buf{};
        defer jbuf.deinit();
        json.formatExecutionResult(&jbuf, elapsed_ms, .{
            .exit_code = 1,
            .stdout = "",
            .stderr = msg_buf.slice(),
            .timed_out = false,
            .diagnostics = &.{},
        });
        writeStdout(jbuf.slice());
    } else {
        writeStderr(msg_buf.slice());
    }
    return 1;
}

fn emitExecution(options: cli.Options, elapsed_ms: f64, res: protocol.ExecutionResult) i32 {
    if (options.json) {
        var jbuf = Buf{};
        defer jbuf.deinit();
        json.formatExecutionResult(&jbuf, elapsed_ms, res);
        writeStdout(jbuf.slice());
    } else {
        if (res.stdout.len > 0) writeStdout(res.stdout);
        if (res.stderr.len > 0) writeStderr(res.stderr);
    }
    return res.exit_code;
}

const ConnectOutcome = union(enum) {
    connected: Conn,
    not_found,
    security_rejected,
};

fn connectOnce(env_block: EnvSlice, endpoint: []const u8) ConnectOutcome {
    if (is_windows) {
        return switch (win.connectEndpointOnce(endpoint)) {
            .connected => |c| .{ .connected = c },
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

fn connectWithTimeout(env_block: EnvSlice, endpoint: []const u8, timeout_ms: u32) ConnectOutcome {
    if (is_windows) {
        return switch (win.connectEndpointWithTimeout(endpoint, timeout_ms)) {
            .connected => |c| .{ .connected = c },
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

fn securityRefusedMessage() []const u8 {
    return if (is_windows)
        "refused to connect to endpoint with untrusted owner"
    else
        "refused to connect to unsafe POSIX socket directory";
}

fn spawnDaemon(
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

const EnsureResult = union(enum) {
    connected: Conn,
    err: []const u8,
};

fn ensureDaemon(env_block: EnvSlice, options: cli.Options, prelude_path: ?[]const u8, endpoint: []const u8) EnsureResult {
    switch (connectWithTimeout(env_block, endpoint, 250)) {
        .connected => |c| return .{ .connected = c },
        .security_rejected => return .{ .err = securityRefusedMessage() },
        .not_found => {},
    }

    if (is_windows) {
        var lock = win.AutoStartLock.acquire(endpoint, 5000);
        defer lock.release();
        switch (connectWithTimeout(env_block, endpoint, 100)) {
            .connected => |c| return .{ .connected = c },
            .security_rejected => return .{ .err = securityRefusedMessage() },
            .not_found => {},
        }
        spawnDaemon(env_block, resolveIdleTtl(env_block, options), resolveSessionTtl(env_block, options), options, prelude_path, endpoint) catch |e| {
            return .{ .err = if (e == error.DaemonNotFound) "fsiond was not found next to fsion; set FSIOND_PATH" else "failed to start fsiond" };
        };
        return switch (connectWithTimeout(env_block, endpoint, 30000)) {
            .connected => |c| .{ .connected = c },
            .security_rejected => .{ .err = securityRefusedMessage() },
            .not_found => .{ .err = "timed out waiting for fsiond to start" },
        };
    } else {
        spawnDaemon(env_block, resolveIdleTtl(env_block, options), resolveSessionTtl(env_block, options), options, prelude_path, endpoint) catch |e| {
            return .{ .err = if (e == error.DaemonNotFound) "fsiond was not found next to fsion; set FSIOND_PATH" else "failed to start fsiond" };
        };
        return switch (connectWithTimeout(env_block, endpoint, 60000)) {
            .connected => |c| .{ .connected = c },
            .security_rejected => .{ .err = securityRefusedMessage() },
            .not_found => .{ .err = "timed out waiting for fsiond to start" },
        };
    }
}

const Delivery = union(enum) {
    not_delivered,
    no_response,
    deadline_expired: i32,
    delivered: struct { resp: protocol.Response, raw_buf: []u8, diags: []protocol.Diagnostic },
};

fn sendAndReceiveImpl(conn: Conn, frame: []const u8, timeout_ms: ?i32, allow_stdin: bool) Delivery {
    const deadline_ns: ?i64 = if (timeout_ms) |t| blk: {
        if (t <= 0) break :blk null;
        // Last-resort client safety net matching Program.fs: timeoutMs + 30000ms.
        const wait_ms: i64 = @as(i64, t) + 30000;
        break :blk nowNs() + wait_ms * 1_000_000;
    } else null;

    if (is_windows) {
        const read_ev = win.createManualEvent() orelse return .not_delivered;
        defer _ = win.CloseHandle(read_ev);
        const write_ev = win.createManualEvent() orelse return .not_delivered;
        defer _ = win.CloseHandle(write_ev);
        const stdin_write_ev = win.createManualEvent() orelse return .not_delivered;
        defer _ = win.CloseHandle(stdin_write_ev);
        const stdin_wake_ev = win.createAutoEvent() orelse return .not_delivered;
        defer _ = win.CloseHandle(stdin_wake_ev);

        if (!win.writeAllPipe(conn, write_ev, frame)) return .not_delivered;

        var stdin_worker = win.StdinWorker.init(conn, stdin_write_ev, stdin_wake_ev);
        defer stdin_worker.stop();

        var resp_buf: []u8 = &.{};
        while (true) {
            const st = win.readFramePipe(conn, read_ev, &resp_buf, deadline_ns);
            if (st == .timed_out) {
                if (resp_buf.len > 0) common.osFree(resp_buf);
                return .{ .deadline_expired = timeout_ms orelse 0 };
            }
            if (st == .eof) {
                if (resp_buf.len > 0) common.osFree(resp_buf);
                return .no_response;
            }
            var diags: []protocol.Diagnostic = &.{};
            const resp = protocol.parseResponse(resp_buf, &diags);
            switch (resp) {
                .stdin_read_request => |raw_max| {
                    if (!allow_stdin) {
                        var eof_chunk = protocol.buildStdinChunkFrame(&.{}, true);
                        const ok = win.writeAllPipe(conn, write_ev, eof_chunk.slice());
                        eof_chunk.deinit();
                        if (!ok) {
                            if (resp_buf.len > 0) common.osFree(resp_buf);
                            return .no_response;
                        }
                        continue;
                    }
                    const clamped: usize = if (raw_max <= 0) 4096 else @min(@as(usize, @intCast(raw_max)), 65536);
                    if (!stdin_worker.enqueue(clamped)) {
                        if (resp_buf.len > 0) common.osFree(resp_buf);
                        return .no_response;
                    }
                    continue;
                },
                .invalid => {
                    protocol.freeDiagnostics(diags);
                    if (resp_buf.len > 0) common.osFree(resp_buf);
                    return .no_response;
                },
                else => return .{ .delivered = .{ .resp = resp, .raw_buf = resp_buf, .diags = diags } },
            }
        }
    } else {
        if (!posix.writeFd(conn, frame)) return .not_delivered;
        var resp_buf: []u8 = &.{};
        var posix_stdin_pending: usize = 0;
        while (true) {
            if (allow_stdin and posix_stdin_pending > 0) {
                const ready = posix.pollConnOrStdin(conn, true, deadline_ns);
                if ((ready & 4) != 0) {
                    if (resp_buf.len > 0) common.osFree(resp_buf);
                    return .{ .deadline_expired = timeout_ms orelse 0 };
                }
                if ((ready & 2) != 0 and (ready & 1) == 0) {
                    const tmp = common.osAlloc(posix_stdin_pending);
                    const rc = posix.readFdSome(0, tmp);
                    const got: usize = if (rc > 0) @intCast(rc) else 0;
                    var chunk = protocol.buildStdinChunkFrame(tmp[0..got], got == 0);
                    _ = posix.writeFd(conn, chunk.slice());
                    chunk.deinit();
                    common.osFree(tmp);
                    posix_stdin_pending = 0;
                    continue;
                }
            }
            const st = posix.readFrameFd(conn, &resp_buf, deadline_ns);
            if (st == .timed_out) {
                if (resp_buf.len > 0) common.osFree(resp_buf);
                return .{ .deadline_expired = timeout_ms orelse 0 };
            }
            if (st == .eof) {
                if (resp_buf.len > 0) common.osFree(resp_buf);
                return .no_response;
            }
            var diags: []protocol.Diagnostic = &.{};
            const resp = protocol.parseResponse(resp_buf, &diags);
            switch (resp) {
                .stdin_read_request => |raw_max| {
                    if (!allow_stdin) {
                        var eof_chunk = protocol.buildStdinChunkFrame(&.{}, true);
                        const ok = posix.writeFd(conn, eof_chunk.slice());
                        eof_chunk.deinit();
                        if (!ok) {
                            if (resp_buf.len > 0) common.osFree(resp_buf);
                            return .no_response;
                        }
                        continue;
                    }
                    const clamped: usize = if (raw_max <= 0) 4096 else @min(@as(usize, @intCast(raw_max)), 65536);
                    posix_stdin_pending = clamped;
                    continue;
                },
                .invalid => {
                    protocol.freeDiagnostics(diags);
                    if (resp_buf.len > 0) common.osFree(resp_buf);
                    return .no_response;
                },
                else => return .{ .delivered = .{ .resp = resp, .raw_buf = resp_buf, .diags = diags } },
            }
        }
    }
}

fn sendAndReceive(conn: Conn, frame: []const u8, timeout_ms: ?i32) Delivery {
    return sendAndReceiveImpl(conn, frame, timeout_ms, true);
}
const StdinLineReader = struct {
    buf: Buf = .{},
    pos: usize = 0,
    eof: bool = false,

    fn deinit(self: *StdinLineReader) void {
        self.buf.deinit();
    }

    fn nextLine(self: *StdinLineReader) ?[]const u8 {
        while (true) {
            if (self.pos < self.buf.len) {
                const rem = self.buf.data[self.pos..self.buf.len];
                if (std.mem.indexOfScalar(u8, rem, '\n')) |nl| {
                    var line = rem[0..nl];
                    self.pos += nl + 1;
                    if (line.len > 0 and line[line.len - 1] == '\r') {
                        line = line[0 .. line.len - 1];
                    }
                    return line;
                }
            }
            if (self.eof) {
                if (self.pos < self.buf.len) {
                    var line = self.buf.data[self.pos..self.buf.len];
                    self.pos = self.buf.len;
                    if (line.len > 0 and line[line.len - 1] == '\r') {
                        line = line[0 .. line.len - 1];
                    }
                    return line;
                }
                return null;
            }
            if (self.pos > 0) {
                const leftover = self.buf.len - self.pos;
                if (leftover > 0) {
                    std.mem.copyForwards(u8, self.buf.data[0..leftover], self.buf.data[self.pos..self.buf.len]);
                }
                self.buf.len = leftover;
                self.pos = 0;
            }
            var tmp: [8192]u8 = undefined;
            const got: usize = if (is_windows)
                win.readStdinSome(&tmp)
            else blk: {
                const rc = posix.readFdSome(0, &tmp);
                break :blk if (rc > 0) @intCast(rc) else 0;
            };
            if (got == 0) {
                self.eof = true;
            } else {
                self.buf.bytes(tmp[0..got]);
            }
        }
    }
};

fn emitBatchLine(id: ?[]const u8, elapsed_ms: f64, res: protocol.ExecutionResult) void {
    var jbuf = Buf{};
    defer jbuf.deinit();
    json.formatExecutionResultWithId(&jbuf, id, elapsed_ms, res);
    jbuf.u8Val('\n');
    writeStdout(jbuf.slice());
}

fn emitBatchError(id: ?[]const u8, elapsed_ms: f64, message: []const u8) void {
    var msg_buf = Buf{};
    defer msg_buf.deinit();
    msg_buf.bytes("fsion: ");
    msg_buf.bytes(message);
    msg_buf.bytes(common.NEWLINE);
    emitBatchLine(id, elapsed_ms, .{
        .exit_code = 1,
        .stdout = "",
        .stderr = msg_buf.slice(),
        .timed_out = false,
        .diagnostics = &.{},
    });
}

fn runBatch(env_block: EnvSlice, base_options: cli.Options, base_prelude: ?[]const u8, endpoint: []const u8) i32 {
    var cached_env = Buf{};
    defer cached_env.deinit();
    if (is_windows) win.writeEnv(&cached_env) else posix.writeEnv(env_block, &cached_env);

    var default_cwd_buf: [4096]u8 = undefined;
    const default_cwd: []const u8 = if (is_windows)
        win.getCwdUtf8()
    else
        posix.getCwdSlice(&default_cwd_buf);
    defer if (is_windows) common.osFree(@constCast(default_cwd));

    var reader = StdinLineReader{};
    defer reader.deinit();

    var reenabled_resolved = false;
    var reenabled_prelude: ?[]const u8 = null;
    var reenabled_error: ?[]const u8 = null;
    defer if (reenabled_prelude) |p| common.osFree(@constCast(p));

    var first_line = true;
    while (reader.nextLine()) |raw_line| {
        var line = raw_line;
        if (first_line) {
            first_line = false;
            if (line.len >= 3 and line[0] == 0xEF and line[1] == 0xBB and line[2] == 0xBF) {
                line = line[3..];
            }
        }
        if (common.isBlank(line)) continue;

        const item_start_ns = nowNs();
        var item = switch (json.parseBatchLine(line)) {
            .err => |msg| {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - item_start_ns)) / 1_000_000.0;
                emitBatchError(null, elapsed_ms, msg);
                continue;
            },
            .ok => |v| v,
        };
        defer item.deinit();

        const eff_session: ?[]const u8 = item.session orelse base_options.session_id;
        const eff_reset: bool = item.reset orelse base_options.reset;
        if (eff_reset and eff_session == null) {
            const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - item_start_ns)) / 1_000_000.0;
            emitBatchError(item.id, elapsed_ms, "reset requires session");
            continue;
        }

        const eff_timeout: ?i32 = item.timeout_ms orelse base_options.timeout_ms;
        var owned_cwd: ?[]u8 = null;
        defer if (owned_cwd) |c| common.osFree(c);
        const eff_cwd: []const u8 = if (item.cwd) |raw_cwd| blk: {
            const abs_cwd = getFullPath(raw_cwd) orelse {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - item_start_ns)) / 1_000_000.0;
                emitBatchError(item.id, elapsed_ms, "invalid working directory");
                continue;
            };
            if (!dirExists(abs_cwd)) {
                common.osFree(abs_cwd);
                var em = Buf{};
                defer em.deinit();
                em.bytes("working directory not found: ");
                em.bytes(raw_cwd);
                const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - item_start_ns)) / 1_000_000.0;
                emitBatchError(item.id, elapsed_ms, em.slice());
                continue;
            }
            owned_cwd = abs_cwd;
            break :blk abs_cwd;
        } else default_cwd;

        const item_has_prelude = item.prelude != null;
        const item_no_prelude = item.no_prelude orelse false;
        if (item_no_prelude and item_has_prelude) {
            const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - item_start_ns)) / 1_000_000.0;
            emitBatchError(item.id, elapsed_ms, "noPrelude cannot be combined with prelude");
            continue;
        }
        const eff_no_prelude: bool = if (item_has_prelude)
            false
        else if (item.no_prelude) |no_prelude|
            no_prelude
        else
            base_options.no_prelude;

        var owned_prelude: ?[]u8 = null;
        defer if (owned_prelude) |p| common.osFree(p);
        const eff_prelude: ?[]const u8 = if (eff_no_prelude)
            null
        else if (item.prelude) |raw_p| blk: {
            const full = resolvePathFrom(eff_cwd, raw_p) orelse {
                var em = Buf{};
                defer em.deinit();
                em.bytes("prelude file not found: ");
                em.bytes(raw_p);
                const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - item_start_ns)) / 1_000_000.0;
                emitBatchError(item.id, elapsed_ms, em.slice());
                continue;
            };
            if (!fileExists(full)) {
                common.osFree(full);
                var em = Buf{};
                defer em.deinit();
                em.bytes("prelude file not found: ");
                em.bytes(raw_p);
                const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - item_start_ns)) / 1_000_000.0;
                emitBatchError(item.id, elapsed_ms, em.slice());
                continue;
            }
            owned_prelude = full;
            break :blk full;
        } else if (base_prelude) |configured| configured
        else if (base_options.no_prelude) blk: {
            if (!reenabled_resolved) {
                reenabled_resolved = true;
                switch (resolvePreludeSelection(env_block, base_options, false)) {
                    .ok => |resolved| reenabled_prelude = resolved,
                    .err => |message| reenabled_error = message,
                }
            }
            if (reenabled_error) |message| {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - item_start_ns)) / 1_000_000.0;
                emitBatchError(item.id, elapsed_ms, message);
                continue;
            }
            break :blk reenabled_prelude;
        } else null;
        const mode: []const u8 = if (item.code != null) "eval" else "file";
        const source: []const u8 = item.code orelse item.file.?;
        const first_arg: []const u8 = if (item.code != null) "eval.fsx" else item.file.?;
        var frame = Buf{};
        defer frame.deinit();
        frame.i32Le(0);
        frame.i32Le(common.PROTOCOL_VERSION);
        frame.u8Val(1); // Execute
        frame.str(mode);
        frame.str(source);
        frame.str(eff_cwd);
        frame.i32Le(@intCast(1 + item.args.len));
        frame.str(first_arg);
        for (item.args) |a| frame.str(a);
        frame.bytes(cached_env.slice());
        frame.u8Val(1); // Always include diagnostics in batch NDJSON responses.
        if (eff_session) |sid| {
            frame.u8Val(1);
            frame.str(sid);
        } else {
            frame.u8Val(0);
        }
        frame.u8Val(if (eff_reset) 1 else 0);
        frame.i32Le(eff_timeout orelse 0);
        frame.u8Val(if (eff_no_prelude) 1 else 0);
        if (eff_prelude) |pp| {
            frame.u8Val(1);
            frame.str(pp);
        } else {
            frame.u8Val(0);
        }
        frame.patchFrameLen();

        var attempt: usize = 0;
        var delivered = false;
        while (attempt < 2 and !delivered) : (attempt += 1) {
            const conn: Conn = blk: {
                if (attempt == 0) {
                    switch (connectOnce(env_block, endpoint)) {
                        .connected => |c| break :blk c,
                        .security_rejected => {
                            const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - item_start_ns)) / 1_000_000.0;
                            emitBatchError(item.id, elapsed_ms, securityRefusedMessage());
                            delivered = true;
                            break :blk undefined;
                        },
                        .not_found => {},
                    }
                }
                switch (ensureDaemon(env_block, base_options, eff_prelude, endpoint)) {
                    .connected => |c| break :blk c,
                    .err => |msg| {
                        const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - item_start_ns)) / 1_000_000.0;
                        emitBatchError(item.id, elapsed_ms, msg);
                        delivered = true;
                        break :blk undefined;
                    },
                }
            };
            if (delivered) break;

            const delivery = sendAndReceiveImpl(conn, frame.slice(), eff_timeout, false);
            closeConn(conn);
            if (delivery == .not_delivered and attempt == 0) continue;

            const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - item_start_ns)) / 1_000_000.0;
            switch (delivery) {
                .delivered => |del| {
                    defer {
                        protocol.freeDiagnostics(del.diags);
                        if (del.raw_buf.len > 0) common.osFree(del.raw_buf);
                    }
                    switch (del.resp) {
                        .executed => |ex| emitBatchLine(item.id, elapsed_ms, ex),
                        .failure => |msg| emitBatchError(item.id, elapsed_ms, msg),
                        else => emitBatchError(item.id, elapsed_ms, "unexpected daemon response"),
                    }
                },
                .no_response => emitBatchError(item.id, elapsed_ms, "fsiond closed the connection without a response"),
                .not_delivered => emitBatchError(item.id, elapsed_ms, "fsiond did not accept the request"),
                .deadline_expired => |tms| {
                    var msg = Buf{};
                    defer msg.deinit();
                    msg.bytes("fsion: script timed out after ");
                    msg.appendI64(tms);
                    msg.bytes(" ms");
                    msg.bytes(common.NEWLINE);
                    emitBatchLine(item.id, elapsed_ms, .{
                        .exit_code = common.TIMEOUT_EXIT_CODE,
                        .stdout = "",
                        .stderr = msg.slice(),
                        .timed_out = true,
                        .diagnostics = &.{},
                    });
                },
            }
            delivered = true;
        }
    }
    return 0;
}

fn sendControlWithFallback(env_block: EnvSlice, endpoint: []const u8, is_shutdown: bool) ?struct { resp: protocol.Response, raw_buf: []u8, diags: []protocol.Diagnostic } {
    var ver: i32 = common.PROTOCOL_VERSION;
    while (ver >= 1) : (ver -= 1) {
        const conn = switch (connectWithTimeout(env_block, endpoint, 250)) {
            .connected => |c| c,
            .not_found, .security_rejected => return null,
        };
        defer closeConn(conn);

        var frame = if (is_shutdown) protocol.buildShutdownFrame(ver) else protocol.buildGetStatusFrame(ver);
        defer frame.deinit();

        switch (sendAndReceive(conn, frame.slice(), null)) {
            .delivered => |d| {
                switch (d.resp) {
                    .failure => |msg| {
                        if (ver > 1 and common.containsAsciiIgnoreCase(msg, "unsupported protocol version")) {
                            protocol.freeDiagnostics(d.diags);
                            if (d.raw_buf.len > 0) common.osFree(d.raw_buf);
                            continue;
                        }
                        return .{ .resp = d.resp, .raw_buf = d.raw_buf, .diags = d.diags };
                    },
                    else => return .{ .resp = d.resp, .raw_buf = d.raw_buf, .diags = d.diags },
                }
            },
            else => return null,
        }
    }
    return null;
}

fn formatStatusLine(out: *Buf, s: protocol.StatusInfo) void {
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
        out.bytes(", idleTtl=");
        out.appendFloatCompact(s.idle_ttl_minutes);
        out.bytes("m, sessionTtl=");
        out.appendFloatCompact(s.session_ttl_minutes);
        out.bytes("m");
    }
    out.bytes(")");
    out.bytes(common.NEWLINE);
}

fn stopDaemon(env_block: EnvSlice, endpoint: []const u8) bool {
    switch (connectWithTimeout(env_block, endpoint, 250)) {
        .not_found => return true,
        .security_rejected => return false,
        .connected => |probe| closeConn(probe),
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
            .connected => |p| {
                closeConn(p);
                sleepMs(100);
            },
        }
    }
    return false;
}

fn buildPingFrame(env_block: EnvSlice, prelude_path: ?[]const u8, no_prelude: bool) Buf {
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

fn buildExecuteFrame(
    env_block: EnvSlice,
    options: cli.Options,
    prelude_path: ?[]const u8,
    mode: []const u8,
    source: []const u8,
    first_arg: []const u8,
    rest_args: [][]const u8,
) Buf {
    var req = Buf{};
    req.i32Le(0);
    req.i32Le(common.PROTOCOL_VERSION);
    req.u8Val(1); // Execute
    req.str(mode);
    req.str(source);
    if (is_windows) win.writeCwd(&req) else posix.writeCwd(&req);
    req.i32Le(@intCast(1 + rest_args.len));
    req.str(first_arg);
    for (rest_args) |a| req.str(a);
    if (is_windows) win.writeEnv(&req) else posix.writeEnv(env_block, &req);
    req.u8Val(if (options.json) 1 else 0);
    if (options.session_id) |sid| {
        req.u8Val(1);
        req.str(sid);
    } else {
        req.u8Val(0);
    }
    req.u8Val(if (options.reset) 1 else 0);
    req.i32Le(options.timeout_ms orelse 0);
    req.u8Val(if (options.no_prelude) 1 else 0);
    if (prelude_path) |pp| {
        req.u8Val(1);
        req.str(pp);
    } else {
        req.u8Val(0);
    }
    req.patchFrameLen();
    return req;
}

fn runWarmup(env_block: EnvSlice, options: cli.Options, prelude_path: ?[]const u8, endpoint: []const u8) u8 {
    const conn = switch (ensureDaemon(env_block, options, prelude_path, endpoint)) {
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
    defer closeConn(conn);

    var frame = buildPingFrame(env_block, prelude_path, options.no_prelude);
    defer frame.deinit();

    switch (sendAndReceive(conn, frame.slice(), null)) {
        .delivered => |d| {
            defer {
                protocol.freeDiagnostics(d.diags);
                if (d.raw_buf.len > 0) common.osFree(d.raw_buf);
            }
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

fn runDaemonStart(env_block: EnvSlice, options: cli.Options, prelude_path: ?[]const u8, endpoint: []const u8) u8 {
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
    const conn = switch (ensureDaemon(env_block, options, prelude_path, endpoint)) {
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
    closeConn(conn);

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

fn handleDelivery(options: cli.Options, start_ns: i64, d: Delivery) i32 {
    const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - start_ns)) / 1_000_000.0;
    switch (d) {
        .delivered => |del| {
            defer {
                protocol.freeDiagnostics(del.diags);
                if (del.raw_buf.len > 0) common.osFree(del.raw_buf);
            }
            return switch (del.resp) {
                .executed => |ex| emitExecution(options, elapsed_ms, ex),
                .failure => |msg| emitFailure(options, elapsed_ms, msg),
                else => emitFailure(options, elapsed_ms, "unexpected daemon response"),
            };
        },
        .no_response => return emitFailure(options, elapsed_ms, "fsiond closed the connection without a response"),
        .not_delivered => return emitFailure(options, elapsed_ms, "fsiond did not accept the request"),
        .deadline_expired => |tms| {
            var msg = Buf{};
            defer msg.deinit();
            msg.bytes("fsion: script timed out after ");
            msg.appendI64(tms);
            msg.bytes(" ms");
            msg.bytes(common.NEWLINE);
            return emitExecution(options, elapsed_ms, .{
                .exit_code = common.TIMEOUT_EXIT_CODE,
                .stdout = "",
                .stderr = msg.slice(),
                .timed_out = true,
                .diagnostics = &.{},
            });
        },
    }
}

fn executeRequest(
    env_block: EnvSlice,
    options: cli.Options,
    prelude_path: ?[]const u8,
    endpoint: []const u8,
    frame: []const u8,
    start_ns: i64,
) i32 {
    if (options.no_daemon) {
        var oneshot_buf = Buf{};
        defer oneshot_buf.deinit();
        const oneshot_ep: []const u8 = blk: {
            if (getEnvVal(env_block, "FSION_ONESHOT_PIPE")) |ep| {
                if (common.hasPathSep(ep)) {
                    const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - start_ns)) / 1_000_000.0;
                    return emitFailure(options, elapsed_ms, "pipe name must not contain path separators");
                }
                break :blk ep;
            }
            oneshot_buf.bytes("fsion-oneshot-");
            oneshot_buf.appendU64(if (is_windows) win.getPid() else posix.getPid());
            oneshot_buf.u8Val('-');
            const rnd: u64 = @bitCast(nowNs());
            var rbytes: [8]u8 = undefined;
            std.mem.writeInt(u64, &rbytes, rnd, .little);
            var hex: [8]u8 = undefined;
            oneshot_buf.bytes(common.formatHexLower(rbytes[0..4], &hex));
            break :blk oneshot_buf.slice();
        };

        switch (connectOnce(env_block, oneshot_ep)) {
            .connected => |existing| {
                closeConn(existing);
                const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - start_ns)) / 1_000_000.0;
                return emitFailure(options, elapsed_ms, "one-shot endpoint is already served by another daemon; refusing to join it");
            },
            .security_rejected => {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - start_ns)) / 1_000_000.0;
                return emitFailure(options, elapsed_ms, securityRefusedMessage());
            },
            .not_found => {},
        }

        spawnDaemon(env_block, null, null, options, prelude_path, oneshot_ep) catch |e| {
            const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - start_ns)) / 1_000_000.0;
            return emitFailure(options, elapsed_ms, if (e == error.DaemonNotFound) "fsiond was not found next to fsion; set FSIOND_PATH" else "failed to start fsiond");
        };
        const conn = switch (connectWithTimeout(env_block, oneshot_ep, 60000)) {
            .connected => |c| c,
            .security_rejected => {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - start_ns)) / 1_000_000.0;
                return emitFailure(options, elapsed_ms, securityRefusedMessage());
            },
            .not_found => {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - start_ns)) / 1_000_000.0;
                return emitFailure(options, elapsed_ms, "timed out waiting for oneshot fsiond to start");
            },
        };
        defer closeConn(conn);
        const delivery = sendAndReceive(conn, frame, options.timeout_ms);
        return handleDelivery(options, start_ns, delivery);
    }

    // Standard warm-daemon path: try direct connect first (0ms fast path), else ensureDaemon.
    var attempt: usize = 0;
    while (attempt < 2) : (attempt += 1) {
        const conn: Conn = blk: {
            if (attempt == 0) {
                switch (connectOnce(env_block, endpoint)) {
                    .connected => |c| break :blk c,
                    .security_rejected => {
                        const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - start_ns)) / 1_000_000.0;
                        return emitFailure(options, elapsed_ms, securityRefusedMessage());
                    },
                    .not_found => {},
                }
            }
            switch (ensureDaemon(env_block, options, prelude_path, endpoint)) {
                .connected => |c| break :blk c,
                .err => |msg| {
                    const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - start_ns)) / 1_000_000.0;
                    return emitFailure(options, elapsed_ms, msg);
                },
            }
        };
        const delivery = sendAndReceive(conn, frame, options.timeout_ms);
        closeConn(conn);
        if (delivery == .not_delivered and attempt == 0) continue;
        return handleDelivery(options, start_ns, delivery);
    }
    const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - start_ns)) / 1_000_000.0;
    return emitFailure(options, elapsed_ms, "fsiond did not accept the request");
}

pub fn main(init: std.process.Init.Minimal) void {
    const start_ns = nowNs();
    if (is_windows) win.ensureUtf8ConsoleOutput();

    const env_block: EnvSlice = if (is_windows) {} else init.environ.block.slice;

    const args: [][]const u8 = if (is_windows)
        win.parseArgs()
    else blk: {
        const raw = init.args.vector;
        if (raw.len <= 1) break :blk &.{};
        const mem = common.osAlloc((raw.len - 1) * @sizeOf([]const u8));
        const slice: [*][]const u8 = @ptrCast(@alignCast(mem.ptr));
        var idx: usize = 1;
        while (idx < raw.len) : (idx += 1) {
            slice[idx - 1] = std.mem.span(raw[idx]);
        }
        break :blk slice[0 .. raw.len - 1];
    };

    const stdin_redir = if (is_windows) win.isStdinRedirected() else posix.isStdinRedirected();
    const parsed = cli.parse(args, stdin_redir);
    const ok = switch (parsed) {
        .err => |msg| {
            var b = Buf{};
            b.bytes("fsion: ");
            b.bytes(msg);
            b.bytes(common.NEWLINE);
            b.bytes(cli.USAGE);
            writeStderr(b.slice());
            common.osExit(1);
        },
        .ok => |v| v,
    };

    const options = ok.options;
    const input = ok.input;

    switch (input) {
        .show_help => {
            writeStdout(cli.USAGE);
            common.osExit(0);
        },
        .show_version => {
            var b = Buf{};
            b.bytes("fsion ");
            b.bytes(common.VERSION_STR);
            b.bytes(common.NEWLINE);
            writeStdout(b.slice());
            common.osExit(0);
        },
        else => {},
    }

    const prelude_path: ?[]const u8 = switch (input) {
        .daemon_stop, .daemon_status => null,
        else => switch (resolveExplicitPrelude(env_block, options)) {
            .ok => |p| p,
            .err => |msg| {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - start_ns)) / 1_000_000.0;
                common.osExit(emitFailure(options, elapsed_ms, msg));
            },
        },
    };

    var default_ep_buf: [192]u8 = undefined;
    const endpoint = resolveEndpoint(env_block, options, &default_ep_buf) catch |e| {
        const elapsed_ms: f64 = @as(f64, @floatFromInt(nowNs() - start_ns)) / 1_000_000.0;
        const msg = if (e == error.InvalidPipeName)
            "pipe name must not contain path separators"
        else
            "failed to resolve default endpoint";
        common.osExit(emitFailure(options, elapsed_ms, msg));
    };

    switch (input) {
        .run_script => |s| {
            var frame = buildExecuteFrame(env_block, options, prelude_path, "file", s.path, s.path, s.args);
            defer frame.deinit();
            common.osExit(executeRequest(env_block, options, prelude_path, endpoint, frame.slice(), start_ns));
        },
        .run_eval => |e| {
            var frame = buildExecuteFrame(env_block, options, prelude_path, "eval", e.code, "eval.fsx", e.args);
            defer frame.deinit();
            common.osExit(executeRequest(env_block, options, prelude_path, endpoint, frame.slice(), start_ns));
        },
        .run_stdin => |s| {
            const code = if (is_windows) win.readAllStdin() else posix.readAllStdin();
            var frame = buildExecuteFrame(env_block, options, prelude_path, "stdin", code, "stdin.fsx", s.args);
            defer frame.deinit();
            common.osExit(executeRequest(env_block, options, prelude_path, endpoint, frame.slice(), start_ns));
        },
        .batch => common.osExit(runBatch(env_block, options, prelude_path, endpoint)),
        .warmup => common.osExit(runWarmup(env_block, options, prelude_path, endpoint)),
        .daemon_status => {
            if (sendControlWithFallback(env_block, endpoint, false)) |st| {
                defer {
                    protocol.freeDiagnostics(st.diags);
                    if (st.raw_buf.len > 0) common.osFree(st.raw_buf);
                }
                if (st.resp == .status) {
                    var out = Buf{};
                    defer out.deinit();
                    formatStatusLine(&out, st.resp.status);
                    writeStdout(out.slice());
                    common.osExit(0);
                }
            }
            var out = Buf{};
            defer out.deinit();
            out.bytes("fsiond not running (endpoint ");
            out.bytes(endpoint);
            out.bytes(")");
            out.bytes(common.NEWLINE);
            writeStdout(out.slice());
            common.osExit(0);
        },
        .daemon_start => common.osExit(runDaemonStart(env_block, options, prelude_path, endpoint)),
        .daemon_stop => {
            if (stopDaemon(env_block, endpoint)) {
                var out = Buf{};
                defer out.deinit();
                out.bytes("fsiond stopped (endpoint ");
                out.bytes(endpoint);
                out.bytes(")");
                out.bytes(common.NEWLINE);
                writeStdout(out.slice());
                common.osExit(0);
            } else {
                var out = Buf{};
                defer out.deinit();
                out.bytes("fsion: fsiond did not stop within the timeout (endpoint ");
                out.bytes(endpoint);
                out.bytes(")");
                out.bytes(common.NEWLINE);
                writeStderr(out.slice());
                common.osExit(1);
            }
        },
        .daemon_restart => {
            if (!stopDaemon(env_block, endpoint)) {
                var out = Buf{};
                defer out.deinit();
                out.bytes("fsion: fsiond did not stop within the timeout (endpoint ");
                out.bytes(endpoint);
                out.bytes(")");
                out.bytes(common.NEWLINE);
                writeStderr(out.slice());
                common.osExit(1);
            }
            common.osExit(runDaemonStart(env_block, options, prelude_path, endpoint));
        },
        .show_help, .show_version => unreachable,
    }
}
