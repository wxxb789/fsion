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
    daemon_doctor,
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
    check: bool = false,
    no_retry: bool = false,
    defines: [][]const u8 = &.{},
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
    "  fsion [options] -- <script.fsx> [args...]\n" ++
    "  fsion [options] --check [--json] <script.fsx>\n" ++
    "  fsion [options] batch [--no-retry]\n" ++
    "  fsion [options] warmup\n" ++
    "  fsion [options] daemon <start|stop|restart|status|doctor>\n" ++
    "\n" ++
    "  --no-daemon           run a single-shot daemon for this invocation only\n" ++
    "  --json                emit a structured JSON result instead of raw streams\n" ++
    "  --check               typecheck only; never executes script code\n" ++
    "  --no-retry            batch only: do not replay an item whose outcome became unknown\n" ++
    "  --pipe <name>         daemon endpoint name (env: FSION_PIPE)\n" ++
    "  --idle-ttl <minutes>  auto-started daemon idle TTL (env: FSION_IDLE_TTL_MINUTES, default 30)\n" ++
    "  --session <id>        reuse a named stateful session inside fsiond\n" ++
    "  --reset               discard the named session before this run (requires --session)\n" ++
    "  --session-ttl <min>   auto-started daemon named-session idle TTL (env: FSION_SESSION_TTL_MINUTES, default 15)\n" ++
    "  --pool-size <n>       warm session pool size for the auto-started daemon; 0 disables warm sessions\n" ++
    "                        (env: FSION_POOL_SIZE, default 4)\n" ++
    "  --timeout <ms>        cancel after this deadline; scripts observe fsionFsiState.CancellationToken; exit 124\n" ++
    "  -d:<SYMBOL>           define a conditional compilation symbol (repeatable; dotnet fsi compatible)\n" ++
    "  --define:<SYMBOL>     same as -d:<SYMBOL>\n" ++
    "  --exec, --quiet, --nologo\n" ++
    "                        accepted for dotnet fsi command-line compatibility (fsion has no banner)\n" ++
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

fn stripSeparator(args: [][]const u8) [][]const u8 {
    for (args, 0..) |arg, i| {
        if (!std.mem.eql(u8, arg, "--")) continue;
        if (i == 0) return args[1..];
        if (i + 1 == args.len) return args[0..i];
        const raw = common.osAlloc((args.len - 1) * @sizeOf([]const u8));
        const slots: [*][]const u8 = @ptrCast(@alignCast(raw.ptr));
        @memcpy(slots[0..i], args[0..i]);
        @memcpy(slots[i .. args.len - 1], args[i + 1 ..]);
        return slots[0 .. args.len - 1];
    }
    return args;
}

fn isDefineSymbol(symbol: []const u8) bool {
    if (symbol.len == 0) return false;
    if (!std.ascii.isAlphabetic(symbol[0]) and symbol[0] != '_') return false;
    for (symbol[1..]) |c| {
        if (!std.ascii.isAlphanumeric(c) and c != '_') return false;
    }
    return true;
}

fn appendDefine(options: *Options, symbol: []const u8, capacity: usize) void {
    if (options.defines.len == 0) {
        const raw = common.osAlloc(capacity * @sizeOf([]const u8));
        options.defines = @as([*][]const u8, @ptrCast(@alignCast(raw.ptr)))[0..0];
    }
    const slots: [*][]const u8 = @ptrCast(@alignCast(@constCast(options.defines.ptr)));
    slots[options.defines.len] = symbol;
    options.defines = slots[0 .. options.defines.len + 1];
}

fn defineFromColonForm(arg: []const u8) ?[]const u8 {
    if (std.mem.startsWith(u8, arg, "-d:") and arg.len > 3) return arg[3..];
    if (std.mem.startsWith(u8, arg, "--define:") and arg.len > 9) return arg[9..];
    return null;
}

fn parseTrailingJson(args: [][]const u8, options: *Options) bool {
    for (args) |arg| {
        if (std.mem.eql(u8, arg, "--json")) {
            options.json = true;
        } else {
            return false;
        }
    }
    return true;
}

pub fn parse(argv: [][]const u8, stdin_redirected: bool) ParseOutcome {
    var options = Options{};
    var outcome: ?ParseOutcome = null;
    var batch_selected = false;
    var index: usize = 0;

    while (outcome == null and index < argv.len) {
        const arg = argv[index];
        if (std.mem.eql(u8, arg, "-h") or std.mem.eql(u8, arg, "--help")) {
            outcome = .{ .ok = .{ .options = options, .input = .show_help } };
        } else if (std.mem.eql(u8, arg, "--version")) {
            outcome = .{ .ok = .{ .options = options, .input = .show_version } };
        } else if (std.mem.eql(u8, arg, "--")) {
            if (batch_selected) {
                outcome = .{ .err = "batch does not accept a script path or trailing arguments" };
                continue;
            }
            if (index + 1 >= argv.len) {
                outcome = .{ .err = "-- requires a script path" };
            } else {
                outcome = .{ .ok = .{ .options = options, .input = .{ .run_script = .{
                    .path = argv[index + 1],
                    .args = argv[index + 2 ..],
                } } } };
            }
        } else if (std.mem.eql(u8, arg, "--no-daemon")) {
            options.no_daemon = true;
            index += 1;
        } else if (std.mem.eql(u8, arg, "--json")) {
            options.json = true;
            index += 1;
        } else if (std.mem.eql(u8, arg, "--check")) {
            options.check = true;
            index += 1;
        } else if (std.mem.eql(u8, arg, "--no-retry")) {
            options.no_retry = true;
            index += 1;
        } else if (std.mem.eql(u8, arg, "--exec") or std.mem.eql(u8, arg, "--quiet") or std.mem.eql(u8, arg, "--nologo")) {
            index += 1;
        } else if (defineFromColonForm(arg)) |symbol| {
            if (!isDefineSymbol(symbol)) {
                outcome = .{ .err = concatErr("invalid conditional compilation symbol: ", symbol) };
            } else {
                appendDefine(&options, symbol, argv.len);
                index += 1;
            }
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
            if (batch_selected) {
                outcome = .{ .err = "batch was specified more than once" };
            } else {
                batch_selected = true;
                index += 1;
            }
        } else if (std.mem.eql(u8, arg, "warmup")) {
            if (batch_selected) {
                outcome = .{ .err = "batch cannot be combined with warmup" };
                continue;
            }
            outcome = .{ .ok = .{ .options = options, .input = .warmup } };
        } else if (std.mem.eql(u8, arg, "daemon")) {
            if (batch_selected) {
                outcome = .{ .err = "batch cannot be combined with daemon" };
                continue;
            }
            if (index + 1 >= argv.len) {
                outcome = .{ .err = "daemon requires one of: start, stop, restart, status, doctor" };
            } else {
                const sub = argv[index + 1];
                const trailing = argv[index + 2 ..];
                if (std.mem.eql(u8, sub, "start")) {
                    outcome = .{ .ok = .{ .options = options, .input = .daemon_start } };
                } else if (std.mem.eql(u8, sub, "stop")) {
                    outcome = .{ .ok = .{ .options = options, .input = .daemon_stop } };
                } else if (std.mem.eql(u8, sub, "restart")) {
                    outcome = .{ .ok = .{ .options = options, .input = .daemon_restart } };
                } else if (std.mem.eql(u8, sub, "status")) {
                    if (parseTrailingJson(trailing, &options)) {
                        outcome = .{ .ok = .{ .options = options, .input = .daemon_status } };
                    } else {
                        outcome = .{ .err = "unknown option after 'daemon status': expected --json" };
                    }
                } else if (std.mem.eql(u8, sub, "doctor")) {
                    if (parseTrailingJson(trailing, &options)) {
                        outcome = .{ .ok = .{ .options = options, .input = .daemon_doctor } };
                    } else {
                        outcome = .{ .err = "unknown option after 'daemon doctor': expected --json" };
                    }
                } else {
                    outcome = .{ .err = concatErr("unknown daemon subcommand: ", sub) };
                }
            }
        } else if (std.mem.eql(u8, arg, "-e")) {
            if (batch_selected) {
                outcome = .{ .err = "batch does not accept -e <code>" };
                continue;
            }
            if (index + 1 >= argv.len) {
                outcome = .{ .err = "-e requires a code argument" };
            } else {
                outcome = .{ .ok = .{ .options = options, .input = .{ .run_eval = .{
                    .code = argv[index + 1],
                    .args = stripSeparator(argv[index + 2 ..]),
                } } } };
            }
        } else if (std.mem.eql(u8, arg, "-")) {
            if (batch_selected) {
                outcome = .{ .err = "batch does not accept a stdin script" };
                continue;
            }
            outcome = .{ .ok = .{ .options = options, .input = .{ .run_stdin = .{
                .args = stripSeparator(argv[index + 1 ..]),
            } } } };
        } else if (arg.len > 0 and arg[0] == '-') {
            outcome = .{ .err = concatErr("unknown option: ", arg) };
        } else {
            if (batch_selected) {
                outcome = .{ .err = "batch does not accept a script path or trailing arguments" };
                continue;
            }
            outcome = .{ .ok = .{ .options = options, .input = .{ .run_script = .{
                .path = arg,
                .args = stripSeparator(argv[index + 1 ..]),
            } } } };
        }
    }

    const res: ParseOutcome = outcome orelse if (batch_selected)
        .{ .ok = .{ .options = options, .input = .batch } }
    else if (stdin_redirected)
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
            if (ok.options.check and ok.options.reset) {
                return .{ .err = "--check cannot be combined with --reset" };
            }
            if (ok.options.check) {
                switch (ok.input) {
                    .run_script, .run_eval => {},
                    else => return .{ .err = "--check requires a script file or -e <code>" },
                }
            }
            if (ok.options.no_retry) {
                switch (ok.input) {
                    .batch => {},
                    else => return .{ .err = "--no-retry is only valid with batch" },
                }
            }
            return res;
        },
    }
}
