const std = @import("std");
const common = @import("common.zig");
const cli = @import("cli.zig");
const protocol = @import("protocol.zig");
const json = @import("json.zig");
const daemon = @import("daemon.zig");
const win = if (common.is_windows) @import("win32.zig") else struct {};
const posix = if (!common.is_windows) @import("posix.zig") else struct {};

const is_windows = common.is_windows;
const Buf = common.Buf;
const Conn = daemon.Conn;
const RawConn = daemon.RawConn;
const EnvSlice = daemon.EnvSlice;

const StdinLineReader = struct {
    buf: Buf = .{},
    pos: usize = 0,
    // Absolute index into `buf` up to which a newline has already been ruled
    // out. Only newly read bytes are scanned, so an N-byte line costs O(N).
    scanned: usize = 0,
    eof: bool = false,

    fn deinit(self: *StdinLineReader) void {
        self.buf.deinit();
    }

    fn nextLine(self: *StdinLineReader) ?[]const u8 {
        while (true) {
            if (self.scanned < self.buf.len) {
                const start = @max(self.pos, self.scanned);

                if (std.mem.indexOfScalar(u8, self.buf.data[start..self.buf.len], '\n')) |offset| {
                    const nl = start + offset;
                    var line = self.buf.data[self.pos..nl];
                    self.pos = nl + 1;
                    self.scanned = self.pos;
                    if (line.len > 0 and line[line.len - 1] == '\r') {
                        line = line[0 .. line.len - 1];
                    }
                    return line;
                }

                self.scanned = self.buf.len;
            }
            if (self.eof) {
                if (self.pos < self.buf.len) {
                    var line = self.buf.data[self.pos..self.buf.len];
                    self.pos = self.buf.len;
                    self.scanned = self.buf.len;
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
                self.scanned = leftover;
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
    daemon.writeStdout(jbuf.slice());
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

fn emitBatchOutcomeUnknown(id: ?[]const u8, elapsed_ms: f64, message: []const u8) void {
    var msg_buf = Buf{};
    defer msg_buf.deinit();
    msg_buf.bytes("fsion: ");
    msg_buf.bytes(message);
    msg_buf.bytes(common.NEWLINE);
    var jbuf = Buf{};
    defer jbuf.deinit();
    json.formatOutcomeUnknown(&jbuf, id, elapsed_ms, .{
        .exit_code = 1,
        .stdout = "",
        .stderr = msg_buf.slice(),
        .timed_out = false,
        .diagnostics = &.{},
    });
    jbuf.u8Val('\n');
    daemon.writeStdout(jbuf.slice());
}

fn probeConnection(conn: *Conn) bool {
    var frame = protocol.buildGetStatusFrame(common.PROTOCOL_VERSION);
    defer frame.deinit();
    switch (daemon.sendAndReceiveImpl(conn, frame.slice(), 5000, .{ .allow_stdin = false })) {
        .delivered => |delivery| {
            defer protocol.freeDiagnostics(delivery.diags);
            return switch (delivery.resp) {
                .status => true,
                else => false,
            };
        },
        else => return false,
    }
}

pub fn run(env_block: EnvSlice, base_options: cli.Options, base_prelude: ?[]const u8, endpoint: []const u8) i32 {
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

    var conn: Conn = undefined;
    var conn_live = false;
    defer if (conn_live) conn.deinit();

    var reenabled_resolved = false;
    var reenabled_prelude: ?[]const u8 = null;
    var reenabled_error: ?[]const u8 = null;
    defer if (reenabled_prelude) |p| common.osFree(@constCast(p));
    // Set after an item loses its connection. A newly connected socket may
    // still belong to the dying generation on POSIX, so prove it answers a
    // control request before sending a non-replayable frame.
    var reconnect_probe = false;
    var probe_attempts: usize = 0;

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

        const item_start_ns = daemon.nowNs();
        var item = switch (json.parseBatchLine(line)) {
            .err => |msg| {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
                emitBatchError(null, elapsed_ms, msg);
                continue;
            },
            .owned_err => |owned| {
                defer common.osFree(owned.data);
                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
                emitBatchError(null, elapsed_ms, owned.slice());
                continue;
            },
            .ok => |v| v,
        };
        defer item.deinit();

        const eff_session: ?[]const u8 = item.session orelse base_options.session_id;
        const eff_reset: bool = item.reset orelse base_options.reset;
        if (eff_reset and eff_session == null) {
            const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
            emitBatchError(item.id, elapsed_ms, "reset requires session");
            continue;
        }

        const eff_timeout: ?i32 = item.timeout_ms orelse base_options.timeout_ms;
        var owned_cwd: ?[]u8 = null;
        defer if (owned_cwd) |c| common.osFree(c);
        const eff_cwd: []const u8 = if (item.cwd) |raw_cwd| blk: {
            const abs_cwd = daemon.getFullPath(raw_cwd) orelse {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
                emitBatchError(item.id, elapsed_ms, "invalid working directory");
                continue;
            };
            if (!daemon.dirExists(abs_cwd)) {
                common.osFree(abs_cwd);
                var em = Buf{};
                defer em.deinit();
                em.bytes("working directory not found: ");
                em.bytes(raw_cwd);
                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
                emitBatchError(item.id, elapsed_ms, em.slice());
                continue;
            }
            owned_cwd = abs_cwd;
            break :blk abs_cwd;
        } else default_cwd;

        const item_has_prelude = item.prelude != null;
        const item_no_prelude = item.no_prelude orelse false;
        if (item_no_prelude and item_has_prelude) {
            const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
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
            const full = daemon.resolvePathFrom(eff_cwd, raw_p) orelse {
                var em = Buf{};
                defer em.deinit();
                em.bytes("prelude file not found: ");
                em.bytes(raw_p);
                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
                emitBatchError(item.id, elapsed_ms, em.slice());
                continue;
            };
            if (!daemon.fileExists(full)) {
                common.osFree(full);
                var em = Buf{};
                defer em.deinit();
                em.bytes("prelude file not found: ");
                em.bytes(raw_p);
                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
                emitBatchError(item.id, elapsed_ms, em.slice());
                continue;
            }
            owned_prelude = full;
            break :blk full;
        } else if (base_prelude) |configured| configured
        else if (base_options.no_prelude) blk: {
            if (!reenabled_resolved) {
                reenabled_resolved = true;
                switch (daemon.resolvePreludeSelection(env_block, base_options, false)) {
                    .ok => |resolved| reenabled_prelude = resolved,
                    .err => |message| reenabled_error = message,
                }
            }
            if (reenabled_error) |message| {
                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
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
        frame.i32Le(@intCast(base_options.defines.len));
        for (base_options.defines) |define| frame.str(define);
        frame.u8Val(0); // CheckOnly
        frame.u8Val(0); // StreamOutput: batch keeps one buffered NDJSON result
        frame.patchFrameLen();

        // One replay of an ambiguous accepted request, plus reconnect attempts for a
        // write that never reached a live daemon. Non-replayable items never retry.
        const item_replayable = item.replayable orelse !base_options.no_retry;
        var attempt: usize = 0;
        probe_attempts = 0;
        var delivered = false;
        while (attempt < 8 and !delivered) : (attempt += 1) {
            // Detect peer close on an idle reused connection before writing any
            // request bytes so mid-stream daemon stop/retirement reconnects
            // cleanly without ever duplicating an accepted request.
            if (conn_live and !conn.isAlive()) {
                conn.deinit();
                conn_live = false;
            }
            if (!conn_live) {
                const raw: RawConn = blk: {
                    if (attempt == 0) {
                        switch (daemon.connectOnce(env_block, endpoint)) {
                            .connected => |c| break :blk c,
                            .security_rejected => {
                                const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
                                emitBatchError(item.id, elapsed_ms, daemon.securityRefusedMessage());
                                delivered = true;
                                break :blk undefined;
                            },
                            .busy, .not_found => {},
                        }
                    }
                    switch (daemon.ensureDaemon(env_block, base_options, eff_prelude, endpoint)) {
                        .connected => |c| break :blk c,
                        .err => |msg| {
                            const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
                            emitBatchError(item.id, elapsed_ms, msg);
                            delivered = true;
                            break :blk undefined;
                        },
                    }
                };
                if (delivered) break;
                conn = daemon.adoptConn(raw) orelse {
                    daemon.closeRaw(raw);
                    const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
                    emitBatchError(item.id, elapsed_ms, "failed to prepare the IPC connection");
                    delivered = true;
                    break;
                };
                conn_live = true;

                if (reconnect_probe and !item_replayable) {
                    if (probe_attempts >= 3) {
                        const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
                        emitBatchError(item.id, elapsed_ms, "fsiond did not become ready after reconnect");
                        delivered = true;
                        break;
                    }
                    probe_attempts += 1;
                    if (!probeConnection(&conn)) {
                        conn.deinit();
                        conn_live = false;
                        daemon.sleepMs(50);
                        continue;
                    }
                }
            }

            const delivery = daemon.sendAndReceiveImpl(&conn, frame.slice(), eff_timeout, .{ .allow_stdin = false });
            // Reconnect when a write left an incomplete frame (safe for every item) or
            // when a complete write was followed by EOF before any response frame
            // (a replay only allowed for replayable items).
            const ambiguous_eof = delivery == .eof_before_response;
            const replayable = item_replayable;
            // A non-replayable item whose frame was fully written must not be replayed:
            // the daemon may have run its side effect before the connection died. A
            // .not_delivered write leaves an incomplete frame, which no daemon executes,
            // so it is safe to reconnect even for a non-replayable item.
            if (delivery == .not_delivered or (ambiguous_eof and replayable)) {
                conn.deinit();
                conn_live = false;
                reconnect_probe = true;
                const retryable = if (ambiguous_eof) attempt == 0 else attempt < 2;
                if (retryable) {
                    // Give a dying generation's pipe instance time to disappear.
                    daemon.sleepMs(50);
                    continue;
                }
            } else if (delivery == .no_response or delivery == .eof_before_response or delivery == .deadline_expired) {
                // A half-read frame or an expired deadline leaves the stream
                // out of sync: never reuse this connection for the next item.
                conn.deinit();
                conn_live = false;
            }

            if (delivery == .no_response or delivery == .eof_before_response or delivery == .not_delivered) {
                reconnect_probe = true;
            } else if (delivery == .delivered) {
                reconnect_probe = false;
            }

            const elapsed_ms: f64 = @as(f64, @floatFromInt(daemon.nowNs() - item_start_ns)) / 1_000_000.0;
            switch (delivery) {
                .delivered => |del| {
                    defer protocol.freeDiagnostics(del.diags);
                    switch (del.resp) {
                        .executed => |ex| emitBatchLine(item.id, elapsed_ms, ex),
                        .failure => |msg| emitBatchError(item.id, elapsed_ms, msg),
                        else => emitBatchError(item.id, elapsed_ms, "unexpected daemon response"),
                    }
                },
                .no_response, .eof_before_response => if (replayable)
                    emitBatchError(item.id, elapsed_ms, "fsiond closed the connection without a response")
                else
                    emitBatchOutcomeUnknown(
                        item.id,
                        elapsed_ms,
                        "the item was dispatched but fsiond disconnected before replying; it was not replayed and may have taken effect",
                    ),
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
