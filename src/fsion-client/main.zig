const std = @import("std");
const common = @import("common.zig");
const cli = @import("cli.zig");
const protocol = @import("protocol.zig");
const json = @import("json.zig");
const daemon = @import("daemon.zig");
const batch = @import("batch.zig");
const doctor = @import("doctor.zig");
const win = if (common.is_windows) @import("win32.zig") else struct {};
const posix = if (!common.is_windows) @import("posix.zig") else struct {};

const is_windows = common.is_windows;
const Buf = common.Buf;
const RawConn = daemon.RawConn;
const EnvSlice = daemon.EnvSlice;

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
        daemon.writeStdout(jbuf.slice());
    } else {
        daemon.writeStderr(msg_buf.slice());
    }
    return 1;
}

fn emitExecution(options: cli.Options, elapsed_ms: f64, res: protocol.ExecutionResult) i32 {
    if (options.json) {
        var jbuf = Buf{};
        defer jbuf.deinit();
        json.formatExecutionResult(&jbuf, elapsed_ms, res);
        daemon.writeStdout(jbuf.slice());
    } else {
        if (res.stdout.len > 0) daemon.writeStdout(res.stdout);
        if (res.stderr.len > 0) daemon.writeStderr(res.stderr);
    }
    return res.exit_code;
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
    req.i32Le(@intCast(options.defines.len));
    for (options.defines) |define| req.str(define);
    req.u8Val(if (options.check) 1 else 0);
    req.u8Val(if (options.json) 0 else 1); // StreamOutput
    req.patchFrameLen();
    return req;
}

fn handleDelivery(options: cli.Options, start_ns: i64, d: daemon.Delivery) i32 {
    const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
    switch (d) {
        .delivered => |del| {
            defer protocol.freeDiagnostics(del.diags);
            return switch (del.resp) {
                .executed => |ex| emitExecution(options, elapsed_ms, ex),
                .failure => |msg| emitFailure(options, elapsed_ms, msg),
                else => emitFailure(options, elapsed_ms, "unexpected daemon response"),
            };
        },
        .no_response => return emitFailure(options, elapsed_ms, "fsiond closed the connection without a response"),
        .eof_before_response => return emitFailure(options, elapsed_ms, "fsiond closed the connection without a response"),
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
            if (daemon.getEnvVal(env_block, "FSION_ONESHOT_PIPE")) |ep| {
                if (common.hasPathSep(ep)) {
                    const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
                    return emitFailure(options, elapsed_ms, "pipe name must not contain path separators");
                }
                break :blk ep;
            }
            oneshot_buf.bytes("fsion-oneshot-");
            oneshot_buf.appendU64(if (is_windows) win.getPid() else posix.getPid());
            oneshot_buf.u8Val('-');
            const rnd: u64 = @bitCast(daemon.nowNs());
            var rbytes: [8]u8 = undefined;
            std.mem.writeInt(u64, &rbytes, rnd, .little);
            var hex: [8]u8 = undefined;
            oneshot_buf.bytes(common.formatHexLower(rbytes[0..4], &hex));
            break :blk oneshot_buf.slice();
        };

        switch (daemon.connectOnce(env_block, oneshot_ep)) {
            .connected => |existing| {
                daemon.closeRaw(existing);
                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
                return emitFailure(options, elapsed_ms, "one-shot endpoint is already served by another daemon; refusing to join it");
            },
            .busy => {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
                return emitFailure(options, elapsed_ms, "one-shot endpoint is already served by another daemon; refusing to join it");
            },
            .security_rejected => {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
                return emitFailure(options, elapsed_ms, daemon.securityRefusedMessage());
            },
            .not_found => {},
        }

        daemon.spawnDaemon(env_block, null, null, options, prelude_path, oneshot_ep) catch |e| {
            const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
            return emitFailure(options, elapsed_ms, if (e == error.DaemonNotFound) "fsiond was not found next to fsion; set FSIOND_PATH" else "failed to start fsiond");
        };
        const raw = switch (daemon.connectWithTimeout(env_block, oneshot_ep, 60000)) {
            .connected => |c| c,
            .security_rejected => {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
                return emitFailure(options, elapsed_ms, daemon.securityRefusedMessage());
            },
            .busy, .not_found => {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
                return emitFailure(options, elapsed_ms, "timed out waiting for oneshot fsiond to start");
            },
        };
        var conn = daemon.adoptConn(raw) orelse {
            daemon.closeRaw(raw);
            const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
            return emitFailure(options, elapsed_ms, "failed to prepare the IPC connection");
        };
        defer conn.deinit();
        const delivery = daemon.sendAndReceiveExecute(&conn, frame, options.timeout_ms, !options.json);
        return handleDelivery(options, start_ns, delivery);
    }

    // Standard warm-daemon path: try direct connect first (0ms fast path), else ensureDaemon.
    var attempt: usize = 0;
    while (attempt < 2) : (attempt += 1) {
        const raw: RawConn = blk: {
            if (attempt == 0) {
                switch (daemon.connectOnce(env_block, endpoint)) {
                    .connected => |c| break :blk c,
                    .security_rejected => {
                        const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
                        return emitFailure(options, elapsed_ms, daemon.securityRefusedMessage());
                    },
                    .busy, .not_found => {},
                }
            }
            switch (daemon.ensureDaemon(env_block, options, prelude_path, endpoint)) {
                .connected => |c| break :blk c,
                .err => |msg| {
                    const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
                    return emitFailure(options, elapsed_ms, msg);
                },
            }
        };
        var conn = daemon.adoptConn(raw) orelse {
            daemon.closeRaw(raw);
            const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
            return emitFailure(options, elapsed_ms, "failed to prepare the IPC connection");
        };
        const delivery = daemon.sendAndReceiveExecute(&conn, frame, options.timeout_ms, !options.json);
        if (delivery == .not_delivered and attempt == 0) {
            conn.deinit();
            continue;
        }
        // The response slices live in conn.resp_buf: keep the connection alive
        // until the delivery has been emitted.
        const exit_code = handleDelivery(options, start_ns, delivery);
        conn.deinit();
        return exit_code;
    }
    const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
    return emitFailure(options, elapsed_ms, "fsiond did not accept the request");
}

pub fn main(init: std.process.Init.Minimal) void {
    const start_ns = daemon.nowNs();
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
            daemon.writeStderr(b.slice());
            common.osExit(1);
        },
        .ok => |v| v,
    };

    const options = ok.options;
    const input = ok.input;

    switch (input) {
        .show_help => {
            daemon.writeStdout(cli.USAGE);
            common.osExit(0);
        },
        .show_version => {
            var b = Buf{};
            b.bytes("fsion ");
            b.bytes(common.VERSION_STR);
            b.bytes(common.NEWLINE);
            daemon.writeStdout(b.slice());
            common.osExit(0);
        },
        else => {},
    }

    const prelude_path: ?[]const u8 = switch (input) {
        .daemon_stop, .daemon_status, .daemon_doctor => null,
        else => switch (daemon.resolveExplicitPrelude(env_block, options)) {
            .ok => |p| p,
            .err => |msg| {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
                common.osExit(emitFailure(options, elapsed_ms, msg));
            },
        },
    };

    var default_ep_buf: [192]u8 = undefined;
    const endpoint = daemon.resolveEndpoint(env_block, options, &default_ep_buf) catch |e| {
        const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - start_ns)) / 1_000_000.0;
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
        .batch => common.osExit(batch.run(env_block, options, prelude_path, endpoint)),
        .warmup => common.osExit(daemon.runWarmup(env_block, options, prelude_path, endpoint)),
        .daemon_status => {
            if (daemon.sendControlWithFallback(env_block, endpoint, false)) |st| {
                defer {
                    protocol.freeDiagnostics(st.diags);
                    if (st.raw_buf.len > 0) common.osFree(st.raw_buf);
                }
                if (st.resp == .status) {
                    var out = Buf{};
                    defer out.deinit();
                    if (options.json) {
                        json.formatStatusInfo(&out, st.resp.status);
                        out.u8Val('\n');
                    } else {
                        daemon.formatStatusLine(&out, st.resp.status);
                    }
                    daemon.writeStdout(out.slice());
                    common.osExit(0);
                }
            }
            var out = Buf{};
            defer out.deinit();
            if (options.json) {
                json.formatStatusNotRunning(&out, endpoint);
                out.u8Val('\n');
            } else {
                out.bytes("fsiond not running (endpoint ");
                out.bytes(endpoint);
                out.bytes(")");
                out.bytes(common.NEWLINE);
            }
            daemon.writeStdout(out.slice());
            common.osExit(0);
        },
        .daemon_doctor => common.osExit(doctor.run(env_block, options, endpoint, null)),
        .daemon_start => common.osExit(daemon.runDaemonStart(env_block, options, prelude_path, endpoint)),
        .daemon_stop => {
            if (daemon.stopDaemon(env_block, endpoint)) {
                var out = Buf{};
                defer out.deinit();
                out.bytes("fsiond stopped (endpoint ");
                out.bytes(endpoint);
                out.bytes(")");
                out.bytes(common.NEWLINE);
                daemon.writeStdout(out.slice());
                common.osExit(0);
            } else {
                var out = Buf{};
                defer out.deinit();
                out.bytes("fsion: fsiond did not stop within the timeout (endpoint ");
                out.bytes(endpoint);
                out.bytes(")");
                out.bytes(common.NEWLINE);
                daemon.writeStderr(out.slice());
                common.osExit(1);
            }
        },
        .daemon_restart => {
            if (!daemon.stopDaemon(env_block, endpoint)) {
                var out = Buf{};
                defer out.deinit();
                out.bytes("fsion: fsiond did not stop within the timeout (endpoint ");
                out.bytes(endpoint);
                out.bytes(")");
                out.bytes(common.NEWLINE);
                daemon.writeStderr(out.slice());
                common.osExit(1);
            }
            common.osExit(daemon.runDaemonStart(env_block, options, prelude_path, endpoint));
        },
        .show_help, .show_version => unreachable,
    }
}
