const std = @import("std");
const common = @import("common.zig");
const Buf = common.Buf;

pub const Input = union(enum) {
    run_script: struct { path: []const u8, args: [][]const u8 },
    run_eval: struct { code: []const u8, args: [][]const u8 },
    run_stdin: struct { args: [][]const u8 },
    batch,
    warmup,
    daemon_start,
    daemon_stop,
    daemon_restart,
    daemon_status,
    show_help,
    show_version,
};

pub const Options = struct {
    no_daemon: bool = false,
    pipe_name: ?[]const u8 = null,
    idle_ttl_minutes: ?f64 = null,
    session_ttl_minutes: ?f64 = null,
    pool_size: ?i32 = null,
    session_id: ?[]const u8 = null,
    reset: bool = false,
    timeout_ms: ?i32 = null,
    prelude_path: ?[]const u8 = null,
    no_prelude: bool = false,
    json: bool = false,
};

pub const ParseOutcome = union(enum) {
    ok: struct { options: Options, input: Input },
    err: []const u8,
};

pub const USAGE: []const u8 =
    "fsion " ++ common.VERSION_STR ++ " - fast F# script runner\n" ++
    "\n" ++
    "Usage:\n" ++
    "  fsion [options] <script.fsx> [args...]\n" ++
    "  fsion [options] -e <code> [args...]\n" ++
    "  fsion [options] - [args...]\n" ++
    "  fsion [options] batch\n" ++
    "  fsion [options] warmup\n" ++
    "  fsion [options] daemon <start|stop|restart|status>\n" ++
    "\n" ++
    "  --no-daemon           run a single-shot daemon for this invocation only\n" ++
    "  --json                emit a structured JSON result instead of raw streams\n" ++
    "  --pipe <name>         daemon endpoint name (env: FSION_PIPE)\n" ++
    "  --idle-ttl <minutes>  auto-started daemon idle TTL (env: FSION_IDLE_TTL_MINUTES, default 30)\n" ++
    "  --session <id>        reuse a named stateful session inside fsiond\n" ++
    "  --reset               discard the named session before this run (requires --session)\n" ++
    "  --session-ttl <min>   auto-started daemon named-session idle TTL (env: FSION_SESSION_TTL_MINUTES, default 15)\n" ++
    "  --pool-size <n>       warm session pool size for the auto-started daemon; 0 disables warm sessions\n" ++
    "                        (env: FSION_POOL_SIZE, default 4)\n" ++
    "  --timeout <ms>        cancel after this deadline; scripts observe fsionFsiState.CancellationToken; exit 124\n" ++
    "  --prelude <path>      evaluate this prelude.fsx in warm sessions (env: FSION_PRELUDE)\n" ++
    "  --no-prelude          do not load the Fsion module or the user prelude\n" ++
    "  -h, --help            show this help\n" ++
    "  --version             show version\n";

fn concatErr(prefix: []const u8, detail: []const u8) []const u8 {
    var b = Buf{};
    b.bytes(prefix);
    b.bytes(detail);
    return b.slice();
}

pub fn parse(argv: [][]const u8, stdin_redirected: bool) ParseOutcome {
    var options = Options{};
    var outcome: ?ParseOutcome = null;
    var index: usize = 0;

    while (outcome == null and index < argv.len) {
        const arg = argv[index];
        if (std.mem.eql(u8, arg, "-h") or std.mem.eql(u8, arg, "--help")) {
            outcome = .{ .ok = .{ .options = options, .input = .show_help } };
        } else if (std.mem.eql(u8, arg, "--version")) {
            outcome = .{ .ok = .{ .options = options, .input = .show_version } };
        } else if (std.mem.eql(u8, arg, "--no-daemon")) {
            options.no_daemon = true;
            index += 1;
        } else if (std.mem.eql(u8, arg, "--json")) {
            options.json = true;
            index += 1;
        } else if (std.mem.eql(u8, arg, "--pipe") and index + 1 < argv.len) {
            const name = argv[index + 1];
            if (common.isBlank(name)) {
                outcome = .{ .err = "--pipe requires a non-empty endpoint name" };
            } else {
                options.pipe_name = name;
                index += 2;
            }
        } else if (std.mem.eql(u8, arg, "--idle-ttl") and index + 1 < argv.len) {
            if (common.parseF64(argv[index + 1])) |v| {
                if (common.isValidTtlMinutes(v)) {
                    options.idle_ttl_minutes = common.clampTtlMinutes(v);
                    index += 2;
                } else {
                    outcome = .{ .err = concatErr("invalid --idle-ttl value: ", argv[index + 1]) };
                }
            } else {
                outcome = .{ .err = concatErr("invalid --idle-ttl value: ", argv[index + 1]) };
            }
        } else if (std.mem.eql(u8, arg, "--session") and index + 1 < argv.len) {
            const sid = argv[index + 1];
            if (common.isBlank(sid)) {
                outcome = .{ .err = "--session requires a non-empty session id" };
            } else {
                options.session_id = sid;
                index += 2;
            }
        } else if (std.mem.eql(u8, arg, "--reset")) {
            options.reset = true;
            index += 1;
        } else if (std.mem.eql(u8, arg, "--session-ttl") and index + 1 < argv.len) {
            if (common.parseF64(argv[index + 1])) |v| {
                if (common.isValidTtlMinutes(v)) {
                    options.session_ttl_minutes = common.clampTtlMinutes(v);
                    index += 2;
                } else {
                    outcome = .{ .err = concatErr("invalid --session-ttl value: ", argv[index + 1]) };
                }
            } else {
                outcome = .{ .err = concatErr("invalid --session-ttl value: ", argv[index + 1]) };
            }
        } else if (std.mem.eql(u8, arg, "--pool-size") and index + 1 < argv.len) {
            if (common.parseI32(argv[index + 1])) |v| {
                if (v >= 0) {
                    options.pool_size = v;
                    index += 2;
                } else {
                    outcome = .{ .err = concatErr("invalid --pool-size value: ", argv[index + 1]) };
                }
            } else {
                outcome = .{ .err = concatErr("invalid --pool-size value: ", argv[index + 1]) };
            }
        } else if (std.mem.eql(u8, arg, "--timeout") and index + 1 < argv.len) {
            if (common.parseI32(argv[index + 1])) |v| {
                if (v > 0) {
                    options.timeout_ms = v;
                    index += 2;
                } else {
                    outcome = .{ .err = concatErr("invalid --timeout value: ", argv[index + 1]) };
                }
            } else {
                outcome = .{ .err = concatErr("invalid --timeout value: ", argv[index + 1]) };
            }
        } else if (std.mem.eql(u8, arg, "--prelude") and index + 1 < argv.len) {
            const p = argv[index + 1];
            if (common.isBlank(p)) {
                outcome = .{ .err = "--prelude requires a non-empty path" };
            } else {
                options.prelude_path = p;
                index += 2;
            }
        } else if (std.mem.eql(u8, arg, "--no-prelude")) {
            options.no_prelude = true;
            index += 1;
        } else if (std.mem.eql(u8, arg, "batch")) {
            outcome = .{ .ok = .{ .options = options, .input = .batch } };
        } else if (std.mem.eql(u8, arg, "warmup")) {
            outcome = .{ .ok = .{ .options = options, .input = .warmup } };
        } else if (std.mem.eql(u8, arg, "daemon")) {
            if (index + 1 >= argv.len) {
                outcome = .{ .err = "daemon requires one of: start, stop, restart, status" };
            } else {
                const sub = argv[index + 1];
                if (std.mem.eql(u8, sub, "start")) {
                    outcome = .{ .ok = .{ .options = options, .input = .daemon_start } };
                } else if (std.mem.eql(u8, sub, "stop")) {
                    outcome = .{ .ok = .{ .options = options, .input = .daemon_stop } };
                } else if (std.mem.eql(u8, sub, "restart")) {
                    outcome = .{ .ok = .{ .options = options, .input = .daemon_restart } };
                } else if (std.mem.eql(u8, sub, "status")) {
                    outcome = .{ .ok = .{ .options = options, .input = .daemon_status } };
                } else {
                    outcome = .{ .err = concatErr("unknown daemon subcommand: ", sub) };
                }
            }
        } else if (std.mem.eql(u8, arg, "-e")) {
            if (index + 1 >= argv.len) {
                outcome = .{ .err = "-e requires a code argument" };
            } else {
                outcome = .{ .ok = .{ .options = options, .input = .{ .run_eval = .{ .code = argv[index + 1], .args = argv[index + 2 ..] } } } };
            }
        } else if (std.mem.eql(u8, arg, "-")) {
            outcome = .{ .ok = .{ .options = options, .input = .{ .run_stdin = .{ .args = argv[index + 1 ..] } } } };
        } else if (arg.len > 0 and arg[0] == '-') {
            outcome = .{ .err = concatErr("unknown option: ", arg) };
        } else {
            outcome = .{ .ok = .{ .options = options, .input = .{ .run_script = .{ .path = arg, .args = argv[index + 1 ..] } } } };
        }
    }

    const res: ParseOutcome = outcome orelse if (stdin_redirected)
        .{ .ok = .{ .options = options, .input = .{ .run_stdin = .{ .args = &.{} } } } }
    else
        .{ .err = "no script file, -e code, or redirected stdin input" };

    switch (res) {
        .err => return res,
        .ok => |ok| {
            if (ok.options.reset and ok.options.session_id == null) {
                return .{ .err = "--reset requires --session <id>" };
            }
            if (ok.options.session_id != null and ok.options.no_daemon) {
                return .{ .err = "--no-daemon cannot be combined with --session <id>" };
            }
            if (ok.input == .batch and ok.options.no_daemon) {
                return .{ .err = "--no-daemon cannot be combined with batch" };
            }
            if (ok.options.no_daemon and ok.options.pipe_name != null) {
                return .{ .err = "--no-daemon cannot be combined with --pipe <name>; a one-shot run never joins a shared daemon" };
            }
            if (ok.options.no_prelude and ok.options.prelude_path != null) {
                return .{ .err = "--no-prelude cannot be combined with --prelude <path>" };
            }
            return res;
        },
    }
}
