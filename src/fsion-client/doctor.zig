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
const EnvSlice = daemon.EnvSlice;

const DaemonSource = enum { env, sibling, missing };

fn pathSeparator() u8 {
    return if (is_windows) '\\' else '/';
}

fn isSeparator(c: u8) bool {
    return c == '/' or (is_windows and c == '\\');
}

fn joinPath(base: []const u8, rest: []const u8) []u8 {
    var b = Buf{};
    defer b.deinit();
    b.bytes(base);
    if (base.len == 0 or !isSeparator(base[base.len - 1])) b.u8Val(pathSeparator());
    b.bytes(rest);
    return common.dupBytes(b.slice());
}

fn dirName(path: []const u8) []const u8 {
    var len = path.len;
    while (len > 0 and !isSeparator(path[len - 1])) len -= 1;
    return path[0..len];
}

fn envPath(env_block: EnvSlice, name: []const u8) ?[]u8 {
    return daemon.getEnvVal(env_block, name);
}

fn exePath() ?[]u8 {
    if (is_windows) return win.getExePathUtf8();
    var buf: [4096]u8 = undefined;
    const path = posix.getExePath(&buf) orelse return null;
    return common.dupBytes(path);
}

fn readFileAlloc(path: []const u8, max_bytes: usize) ?[]u8 {
    return daemon.readFileAlloc(path, max_bytes);
}

fn findOnPath(env_block: EnvSlice, name: []const u8) bool {
    const raw = envPath(env_block, "PATH") orelse return false;
    defer common.osFree(raw);
    const separator: u8 = if (is_windows) ';' else ':';
    var it = std.mem.splitScalar(u8, raw, separator);
    while (it.next()) |dir| {
        if (dir.len == 0) continue;
        const candidate = joinPath(dir, name);
        defer common.osFree(candidate);
        if (daemon.fileExists(candidate)) return true;
    }
    return false;
}

const Values = struct {
    exe: ?[]u8 = null,
    daemon_path: ?[]u8 = null,
    daemon_exists: bool = false,
    daemon_source: DaemonSource = .missing,
    runtime_config: ?[]u8 = null,
    runtime_config_exists: bool = false,
    runtime_tfm: ?[]u8 = null,
    runtime_framework: ?[]u8 = null,
    runtime_framework_version: ?[]u8 = null,
    runtime_roll_forward: ?[]u8 = null,
    dotnet_on_path: bool = false,
    prelude_path: ?[]u8 = null,
    prelude_exists: bool = false,
    prelude_error: ?[]const u8 = null,
    config_dir: ?[]u8 = null,
    cache_dir: ?[]u8 = null,

    fn deinit(self: *Values) void {
        if (self.exe) |v| common.osFree(v);
        if (self.daemon_path) |v| common.osFree(v);
        if (self.runtime_config) |v| common.osFree(v);
        if (self.runtime_tfm) |v| common.osFree(v);
        if (self.runtime_framework) |v| common.osFree(v);
        if (self.runtime_framework_version) |v| common.osFree(v);
        if (self.runtime_roll_forward) |v| common.osFree(v);
        if (self.prelude_path) |v| common.osFree(v);
        if (self.config_dir) |v| common.osFree(v);
        if (self.cache_dir) |v| common.osFree(v);
        self.* = .{};
    }
};

fn defaultConfigDir(env_block: EnvSlice) ?[]u8 {
    if (envPath(env_block, "FSION_CONFIG_DIR")) |configured| return configured;
    if (is_windows) {
        const appdata = envPath(env_block, "APPDATA") orelse return null;
        defer common.osFree(appdata);
        return joinPath(appdata, "fsion");
    }
    const home = envPath(env_block, "HOME") orelse return null;
    defer common.osFree(home);
    if (common.is_macos) {
        const base = joinPath(home, "Library");
        defer common.osFree(base);
        const support = joinPath(base, "Application Support");
        defer common.osFree(support);
        return joinPath(support, "fsion");
    }
    if (envPath(env_block, "XDG_CONFIG_HOME")) |xdg| {
        defer common.osFree(xdg);
        return joinPath(xdg, "fsion");
    }
    const dot_dir = joinPath(home, ".config");
    defer common.osFree(dot_dir);
    return joinPath(dot_dir, "fsion");
}

fn defaultCacheDir(env_block: EnvSlice) ?[]u8 {
    if (envPath(env_block, "FSION_CACHE_DIR")) |configured| return configured;
    var base: ?[]u8 = null;
    defer if (base) |v| common.osFree(v);
    if (is_windows) {
        base = envPath(env_block, "LOCALAPPDATA");
    } else if (envPath(env_block, "XDG_CACHE_HOME")) |xdg| {
        base = xdg;
    } else if (envPath(env_block, "HOME")) |home| {
        defer common.osFree(home);
        const dot = joinPath(home, ".cache");
        defer common.osFree(dot);
        base = common.dupBytes(dot);
    }
    const root = base orelse return null;
    const fsion_root = joinPath(root, "fsion");
    defer common.osFree(fsion_root);
    return joinPath(fsion_root, "nuget-cache");
}

fn loadRuntime(values: *Values, daemon_path: ?[]const u8) void {
    const path = daemon_path orelse return;
    const dir = dirName(path);
    const config_path = joinPath(dir, "fsiond.runtimeconfig.json");
    values.runtime_config = config_path;
    values.runtime_config_exists = daemon.fileExists(config_path);
    if (values.daemon_path) |p| values.daemon_exists = daemon.fileExists(p);
    if (!values.runtime_config_exists) return;
    const doc = readFileAlloc(config_path, 1024 * 1024) orelse return;
    defer common.osFree(doc);
    var scratch = Buf{};
    defer scratch.deinit();
    if (json.findJsonStringField(doc, "tfm", &scratch)) |v| values.runtime_tfm = common.dupBytes(v);
    if (json.findJsonStringField(doc, "rollForward", &scratch)) |v| values.runtime_roll_forward = common.dupBytes(v);
    if (json.findJsonStringField(doc, "version", &scratch)) |v| values.runtime_framework_version = common.dupBytes(v);
    if (json.findJsonStringField(doc, "name", &scratch)) |v| values.runtime_framework = common.dupBytes(v);
}

fn resolvePrelude(values: *Values, env_block: EnvSlice, options: cli.Options) void {
    const resolved = daemon.resolvePreludeSelection(env_block, options, false);
    switch (resolved) {
        .err => |message| {
            values.prelude_error = common.dupBytes(message);
        },
        .ok => |path| {
            if (path) |p| {
                values.prelude_path = common.dupBytes(p);
            } else if (values.config_dir) |config| {
                const candidate = joinPath(config, "prelude.fsx");
                if (daemon.fileExists(candidate)) {
                    values.prelude_path = candidate;
                } else {
                    common.osFree(candidate);
                }
            }
        },
    }
    if (values.prelude_path) |p| values.prelude_exists = daemon.fileExists(p);
}

fn writePlainStatus(out: *Buf, running: bool, status: ?protocol.StatusInfo) void {
    if (!running) {
        out.bytes("daemon: not running");
        out.bytes(common.NEWLINE);
        return;
    }
    const s = status.?;
    out.bytes("daemon: running (pid=");
    out.appendI64(s.pid);
    out.bytes(", uptimeMs=");
    out.appendI64(s.uptime_ms);
    out.bytes(", idleMs=");
    out.appendI64(s.idle_ms);
    out.bytes(", warm=");
    out.bytes(if (s.warm) "True" else "False");
    out.bytes(", protocol=");
    out.appendI64(s.protocol_version);
    out.bytes(", tfm=");
    out.bytes(s.target_framework);
    out.bytes(")");
    out.bytes(common.NEWLINE);
}

fn writeJson(out: *Buf, values: *Values, endpoint: []const u8, running: bool, status: ?protocol.StatusInfo) void {
    out.bytes("{\"fsion\":{\"path\":");
    if (values.exe) |p| json.appendJsonString(out, p) else out.bytes("null");
    out.bytes("},\"fsiond\":{\"path\":");
    if (values.daemon_path) |p| json.appendJsonString(out, p) else out.bytes("null");
    out.bytes(",\"exists\":");
    out.bytes(if (values.daemon_exists) "true" else "false");
    out.bytes(",\"source\":");
    json.appendJsonString(out, switch (values.daemon_source) {
        .env => "FSIOND_PATH",
        .sibling => "sibling",
        .missing => "missing",
    });
    out.bytes("},\"endpoint\":");
    json.appendJsonString(out, endpoint);
    out.bytes(",\"daemon\":");
    if (running) {
        json.formatStatusInfo(out, status.?);
    } else {
        json.formatStatusNotRunning(out, endpoint);
    }
    out.bytes(",\"runtime\":{\"runtimeConfig\":");
    if (values.runtime_config) |p| json.appendJsonString(out, p) else out.bytes("null");
    out.bytes(",\"exists\":");
    out.bytes(if (values.runtime_config_exists) "true" else "false");
    out.bytes(",\"tfm\":");
    if (values.runtime_tfm) |v| json.appendJsonString(out, v) else out.bytes("null");
    out.bytes(",\"framework\":");
    if (values.runtime_framework) |v| json.appendJsonString(out, v) else out.bytes("null");
    out.bytes(",\"frameworkVersion\":");
    if (values.runtime_framework_version) |v| json.appendJsonString(out, v) else out.bytes("null");
    out.bytes(",\"rollForward\":");
    if (values.runtime_roll_forward) |v| json.appendJsonString(out, v) else out.bytes("null");
    out.bytes(",\"dotnetOnPath\":");
    out.bytes(if (values.dotnet_on_path) "true" else "false");
    out.bytes("},\"prelude\":{\"path\":");
    if (values.prelude_path) |p| json.appendJsonString(out, p) else out.bytes("null");
    out.bytes(",\"exists\":");
    out.bytes(if (values.prelude_exists) "true" else "false");
    out.bytes(",\"configDir\":");
    if (values.config_dir) |p| json.appendJsonString(out, p) else out.bytes("null");
    if (values.prelude_error) |message| {
        out.bytes(",\"error\":");
        json.appendJsonString(out, message);
    }
    out.bytes("},\"cacheDir\":");
    if (values.cache_dir) |p| json.appendJsonString(out, p) else out.bytes("null");
    out.u8Val('}');
}

pub fn run(env_block: EnvSlice, options: cli.Options, endpoint: []const u8, prelude_path: ?[]const u8) u8 {
    var values = Values{};
    defer values.deinit();

    values.exe = exePath();
    values.daemon_path = if (is_windows) win.findDaemonBinary() else posix.findDaemonBinary(env_block);
    if (daemon.hasEnv(env_block, "FSIOND_PATH")) {
        values.daemon_source = .env;
    } else if (values.daemon_path != null) {
        values.daemon_source = .sibling;
    }
    if (values.daemon_source != .missing and values.daemon_path == null) values.daemon_source = .missing;
    values.config_dir = defaultConfigDir(env_block);
    values.cache_dir = defaultCacheDir(env_block);
    values.dotnet_on_path = findOnPath(env_block, if (is_windows) "dotnet.exe" else "dotnet");
    loadRuntime(&values, values.daemon_path);

    if (prelude_path) |p| {
        values.prelude_path = common.dupBytes(p);
        values.prelude_exists = daemon.fileExists(p);
    } else {
        resolvePrelude(&values, env_block, options);
    }

    var status: ?protocol.StatusInfo = null;
    var status_buf: []u8 = &.{};
    var status_diags: []protocol.Diagnostic = &.{};
    if (daemon.sendControlWithFallback(env_block, endpoint, false)) |st| {
        status_buf = st.raw_buf;
        status_diags = st.diags;
        if (st.resp == .status) status = st.resp.status;
    }
    defer {
        protocol.freeDiagnostics(status_diags);
        if (status_buf.len > 0) common.osFree(status_buf);
    }

    if (options.json) {
        var out = Buf{};
        defer out.deinit();
        writeJson(&out, &values, endpoint, status != null, status);
        out.u8Val('\n');
        daemon.writeStdout(out.slice());
    } else {
        var out = Buf{};
        defer out.deinit();
        out.bytes("fsion binary: ");
        if (values.exe) |p| out.bytes(p) else out.bytes("<unknown>");
        out.bytes(common.NEWLINE);
        out.bytes("fsiond binary: ");
        if (values.daemon_path) |p| out.bytes(p) else out.bytes("<missing>");
        out.bytes(" (exists=");
        out.bytes(if (values.daemon_exists) "true" else "false");
        out.bytes(", source=");
        out.bytes(switch (values.daemon_source) {
            .env => "FSIOND_PATH",
            .sibling => "sibling",
            .missing => "missing",
        });
        out.bytes(")");
        out.bytes(common.NEWLINE);
        out.bytes("endpoint: ");
        out.bytes(endpoint);
        out.bytes(common.NEWLINE);
        writePlainStatus(&out, status != null, status);
        out.bytes("runtimeconfig: ");
        if (values.runtime_config) |p| out.bytes(p) else out.bytes("<none>");
        out.bytes(" (exists=");
        out.bytes(if (values.runtime_config_exists) "true" else "false");
        out.bytes(", tfm=");
        out.bytes(values.runtime_tfm orelse "?");
        out.bytes(", framework=");
        out.bytes(values.runtime_framework orelse "?");
        out.bytes(" ");
        out.bytes(values.runtime_framework_version orelse "?");
        out.bytes(", rollForward=");
        out.bytes(values.runtime_roll_forward orelse "?");
        out.bytes(")");
        out.bytes(common.NEWLINE);
        out.bytes("dotnet on PATH: ");
        out.bytes(if (values.dotnet_on_path) "true" else "false");
        out.bytes(common.NEWLINE);
        out.bytes("prelude: ");
        if (values.prelude_path) |p| out.bytes(p) else out.bytes("<none>");
        out.bytes(" (exists=");
        out.bytes(if (values.prelude_exists) "true" else "false");
        out.bytes(")");
        out.bytes(common.NEWLINE);
        if (values.prelude_error) |message| {
            out.bytes("prelude error: ");
            out.bytes(message);
            out.bytes(common.NEWLINE);
        }
        out.bytes("config dir: ");
        if (values.config_dir) |p| out.bytes(p) else out.bytes("<none>");
        out.bytes(common.NEWLINE);
        out.bytes("cache dir: ");
        if (values.cache_dir) |p| out.bytes(p) else out.bytes("<none>");
        out.bytes(common.NEWLINE);
        daemon.writeStdout(out.slice());
    }

    return if (values.daemon_exists) 0 else 1;
}
