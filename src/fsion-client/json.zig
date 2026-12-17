const std = @import("std");
const common = @import("common.zig");
const protocol = @import("protocol.zig");
const Buf = common.Buf;

pub fn appendJsonString(out: *Buf, s: []const u8) void {
    out.u8Val('"');
    const hex = "0123456789ABCDEF";
    for (s) |c| {
        switch (c) {
            '"' => out.bytes("\\\""),
            '\\' => out.bytes("\\\\"),
            '\n' => out.bytes("\\n"),
            '\r' => out.bytes("\\r"),
            '\t' => out.bytes("\\t"),
            0x08 => out.bytes("\\b"),
            0x0C => out.bytes("\\f"),
            else => {
                if (c < 0x20) {
                    out.bytes("\\u00");
                    out.u8Val(hex[c >> 4]);
                    out.u8Val(hex[c & 0x0f]);
                } else {
                    out.u8Val(c);
                }
            },
        }
    }
    out.u8Val('"');
}

fn formatExecutionResultCore(
    out: *Buf,
    id: ?[]const u8,
    elapsed_ms: f64,
    res: protocol.ExecutionResult,
    error_category: ?[]const u8,
) void {
    out.u8Val('{');
    if (id) |item_id| {
        out.bytes("\"id\":");
        appendJsonString(out, item_id);
        out.u8Val(',');
    }
    if (error_category) |category| {
        out.bytes("\"error\":");
        appendJsonString(out, category);
        out.u8Val(',');
    }
    out.bytes("\"exitCode\":");
    out.appendI64(res.exit_code);
    out.bytes(",\"stdout\":");
    appendJsonString(out, res.stdout);
    out.bytes(",\"stderr\":");
    appendJsonString(out, res.stderr);
    out.bytes(",\"timedOut\":");
    out.bytes(if (res.timed_out) "true" else "false");
    out.bytes(",\"elapsedMs\":");
    out.appendFloatCompact(elapsed_ms);
    out.bytes(",\"diagnostics\":[");
    for (res.diagnostics, 0..) |d, idx| {
        if (idx > 0) out.u8Val(',');
        out.bytes("{\"code\":");
        appendJsonString(out, d.code);
        out.bytes(",\"number\":");
        out.appendI64(d.number);
        out.bytes(",\"severity\":");
        appendJsonString(out, d.severity);
        out.bytes(",\"message\":");
        appendJsonString(out, d.message);
        out.bytes(",\"file\":");
        appendJsonString(out, d.file);
        out.bytes(",\"startLine\":");
        out.appendI64(d.start_line);
        out.bytes(",\"startColumn\":");
        out.appendI64(d.start_column);
        out.bytes(",\"endLine\":");
        out.appendI64(d.end_line);
        out.bytes(",\"endColumn\":");
        out.appendI64(d.end_column);
        out.u8Val('}');
    }
    out.bytes("]}");
}

pub fn formatExecutionResultWithId(out: *Buf, id: ?[]const u8, elapsed_ms: f64, res: protocol.ExecutionResult) void {
    formatExecutionResultCore(out, id, elapsed_ms, res, null);
}

pub fn formatOutcomeUnknown(out: *Buf, id: ?[]const u8, elapsed_ms: f64, res: protocol.ExecutionResult) void {
    formatExecutionResultCore(out, id, elapsed_ms, res, "outcomeUnknown");
}

pub fn formatExecutionResult(out: *Buf, elapsed_ms: f64, res: protocol.ExecutionResult) void {
    formatExecutionResultWithId(out, null, elapsed_ms, res);
}

pub fn formatStatusInfo(out: *Buf, s: protocol.StatusInfo) void {
    out.bytes("{\"running\":true,\"pid\":");
    out.appendI64(s.pid);
    out.bytes(",\"endpoint\":");
    appendJsonString(out, s.endpoint);
    out.bytes(",\"uptimeMs\":");
    out.appendI64(s.uptime_ms);
    out.bytes(",\"idleMs\":");
    out.appendI64(s.idle_ms);
    out.bytes(",\"executed\":");
    out.appendI64(s.executed);
    out.bytes(",\"warm\":");
    out.bytes(if (s.warm) "true" else "false");
    out.bytes(",\"protocolVersion\":");
    out.appendI64(s.protocol_version);
    out.bytes(",\"targetFramework\":");
    appendJsonString(out, s.target_framework);
    out.bytes(",\"buildFingerprint\":");
    appendJsonString(out, s.build_fingerprint);
    out.bytes(",\"poolSize\":");
    out.appendI64(s.pool_size);
    out.bytes(",\"idleTtlMinutes\":");
    out.appendFloatCompact(s.idle_ttl_minutes);
    out.bytes(",\"sessionTtlMinutes\":");
    out.appendFloatCompact(s.session_ttl_minutes);
    out.bytes(",\"generationId\":");
    appendJsonString(out, s.generation_id);
    out.bytes(",\"warmTarget\":");
    out.appendI64(s.warm_target);
    out.bytes(",\"warmMax\":");
    out.appendI64(s.warm_max);
    out.u8Val('}');
}

pub fn formatStatusNotRunning(out: *Buf, endpoint: []const u8) void {
    out.bytes("{\"running\":false,\"endpoint\":");
    appendJsonString(out, endpoint);
    out.u8Val('}');
}

/// Minimal `"key": "value"` scanner for the generated fsiond.runtimeconfig.json.
/// Returns a slice into `doc`; escaped or unterminated strings return null.
pub fn findJsonStringField(doc: []const u8, key: []const u8) ?[]const u8 {
    var i: usize = 0;
    while (i < doc.len) {
        if (doc[i] != '"') {
            i += 1;
            continue;
        }
        const name_start = i + 1;
        var j = name_start;
        while (j < doc.len and doc[j] != '"') {
            if (doc[j] == '\\') return null;
            j += 1;
        }
        if (j >= doc.len) return null;
        const name = doc[name_start..j];
        i = j + 1;
        if (!std.mem.eql(u8, name, key)) continue;
        while (i < doc.len and (doc[i] == ' ' or doc[i] == '\t' or doc[i] == '\r' or doc[i] == '\n')) i += 1;
        if (i >= doc.len or doc[i] != ':') continue;
        i += 1;
        while (i < doc.len and (doc[i] == ' ' or doc[i] == '\t' or doc[i] == '\r' or doc[i] == '\n')) i += 1;
        if (i >= doc.len or doc[i] != '"') return null;
        i += 1;
        const value_start = i;
        while (i < doc.len and doc[i] != '"') {
            if (doc[i] == '\\') return null;
            i += 1;
        }
        if (i >= doc.len) return null;
        return doc[value_start..i];
    }
    return null;
}

pub const BatchItem = struct {
    id: ?[]u8 = null,
    code: ?[]u8 = null,
    file: ?[]u8 = null,
    args: [][]u8 = &.{},
    cwd: ?[]u8 = null,
    session: ?[]u8 = null,
    reset: ?bool = null,
    timeout_ms: ?i32 = null,
    no_prelude: ?bool = null,
    prelude: ?[]u8 = null,
    replayable: ?bool = null,

    pub fn deinit(self: *BatchItem) void {
        if (self.id) |s| common.osFree(s);
        if (self.code) |s| common.osFree(s);
        if (self.file) |s| common.osFree(s);
        if (self.cwd) |s| common.osFree(s);
        if (self.session) |s| common.osFree(s);
        if (self.prelude) |s| common.osFree(s);
        for (self.args) |a| common.osFree(a);
        if (self.args.len > 0) {
            const p: [*]u8 = @ptrCast(self.args.ptr);
            common.osFree(p[0 .. self.args.len * @sizeOf([]u8)]);
        }
        self.* = .{};
    }
};

pub const BatchParseResult = union(enum) {
    ok: BatchItem,
    err: []const u8,
    /// Heap-backed error text owned by the caller, which must free it.
    owned_err: Buf,
};

const Parser = struct {
    s: []const u8,
    pos: usize = 0,

    fn skipWs(self: *Parser) void {
        while (self.pos < self.s.len) {
            const c = self.s[self.pos];
            if (c == ' ' or c == '\t' or c == '\r' or c == '\n') {
                self.pos += 1;
            } else break;
        }
    }

    fn peek(self: *Parser) ?u8 {
        self.skipWs();
        if (self.pos >= self.s.len) return null;
        return self.s[self.pos];
    }

    fn parseHex4(self: *Parser) ?u21 {
        if (self.pos + 4 > self.s.len) return null;
        var val: u21 = 0;
        for (0..4) |_| {
            const c = self.s[self.pos];
            self.pos += 1;
            const d: u21 = if (c >= '0' and c <= '9')
                c - '0'
            else if (c >= 'a' and c <= 'f')
                10 + (c - 'a')
            else if (c >= 'A' and c <= 'F')
                10 + (c - 'A')
            else
                return null;
            val = (val << 4) | d;
        }
        return val;
    }

    fn appendUtf8(out: *Buf, cp: u21) void {
        if (cp <= 0x7F) {
            out.u8Val(@intCast(cp));
        } else if (cp <= 0x7FF) {
            out.u8Val(@intCast(0xC0 | (cp >> 6)));
            out.u8Val(@intCast(0x80 | (cp & 0x3F)));
        } else if (cp <= 0xFFFF) {
            out.u8Val(@intCast(0xE0 | (cp >> 12)));
            out.u8Val(@intCast(0x80 | ((cp >> 6) & 0x3F)));
            out.u8Val(@intCast(0x80 | (cp & 0x3F)));
        } else {
            out.u8Val(@intCast(0xF0 | (cp >> 18)));
            out.u8Val(@intCast(0x80 | ((cp >> 12) & 0x3F)));
            out.u8Val(@intCast(0x80 | ((cp >> 6) & 0x3F)));
            out.u8Val(@intCast(0x80 | (cp & 0x3F)));
        }
    }

    fn parseString(self: *Parser) ?[]u8 {
        self.skipWs();
        if (self.pos >= self.s.len or self.s[self.pos] != '"') return null;
        self.pos += 1;
        var out = Buf{};
        while (self.pos < self.s.len) {
            const c = self.s[self.pos];
            self.pos += 1;
            if (c == '"') {
                defer out.deinit();
                if (out.len == 0) return &.{};
                // Return an exact-sized copy so POSIX page_allocator.free unmaps the entire allocation.
                return common.dupBytes(out.slice());
            }
            if (c < 0x20) {
                out.deinit();
                return null;
            }
            if (c == '\\') {
                if (self.pos >= self.s.len) {
                    out.deinit();
                    return null;
                }
                const esc = self.s[self.pos];
                self.pos += 1;
                switch (esc) {
                    '"' => out.u8Val('"'),
                    '\\' => out.u8Val('\\'),
                    '/' => out.u8Val('/'),
                    'b' => out.u8Val(0x08),
                    'f' => out.u8Val(0x0C),
                    'n' => out.u8Val('\n'),
                    'r' => out.u8Val('\r'),
                    't' => out.u8Val('\t'),
                    'u' => {
                        const unit1 = self.parseHex4() orelse {
                            out.deinit();
                            return null;
                        };
                        if (unit1 >= 0xD800 and unit1 <= 0xDBFF) {
                            if (self.pos + 2 <= self.s.len and self.s[self.pos] == '\\' and self.s[self.pos + 1] == 'u') {
                                self.pos += 2;
                                const unit2 = self.parseHex4() orelse {
                                    out.deinit();
                                    return null;
                                };
                                if (unit2 < 0xDC00 or unit2 > 0xDFFF) {
                                    out.deinit();
                                    return null;
                                }
                                const cp: u21 = 0x10000 + ((unit1 - 0xD800) << 10) + (unit2 - 0xDC00);
                                appendUtf8(&out, cp);
                            } else {
                                out.deinit();
                                return null;
                            }
                        } else if (unit1 >= 0xDC00 and unit1 <= 0xDFFF) {
                            out.deinit();
                            return null;
                        } else {
                            appendUtf8(&out, unit1);
                        }
                    },
                    else => {
                        out.deinit();
                        return null;
                    },
                }
            } else {
                out.u8Val(c);
            }
        }
        out.deinit();
        return null;
    }

    fn parseBool(self: *Parser) ?bool {
        self.skipWs();
        if (self.pos + 4 <= self.s.len and std.mem.eql(u8, self.s[self.pos .. self.pos + 4], "true")) {
            self.pos += 4;
            return true;
        }
        if (self.pos + 5 <= self.s.len and std.mem.eql(u8, self.s[self.pos .. self.pos + 5], "false")) {
            self.pos += 5;
            return false;
        }
        return null;
    }

    fn parseNull(self: *Parser) bool {
        self.skipWs();
        if (self.pos + 4 <= self.s.len and std.mem.eql(u8, self.s[self.pos .. self.pos + 4], "null")) {
            self.pos += 4;
            return true;
        }
        return false;
    }

    fn parseInt(self: *Parser) ?i32 {
        self.skipWs();
        const start = self.pos;
        if (self.pos < self.s.len and self.s[self.pos] == '-') self.pos += 1;
        const digits_start = self.pos;
        while (self.pos < self.s.len and self.s[self.pos] >= '0' and self.s[self.pos] <= '9') self.pos += 1;
        if (self.pos == digits_start) return null;
        return common.parseI32(self.s[start..self.pos]);
    }

    fn skipValue(self: *Parser, depth: usize) bool {
        if (depth > 32) return false;
        const c = self.peek() orelse return false;
        switch (c) {
            '"' => {
                const str_val = self.parseString() orelse return false;
                common.osFree(str_val);
                return true;
            },
            '{' => {
                self.pos += 1;
                if (self.peek() == '}') {
                    self.pos += 1;
                    return true;
                }
                while (true) {
                    const k = self.parseString() orelse return false;
                    common.osFree(k);
                    if (self.peek() != ':') return false;
                    self.pos += 1;
                    if (!self.skipValue(depth + 1)) return false;
                    const next = self.peek() orelse return false;
                    if (next == '}') {
                        self.pos += 1;
                        return true;
                    }
                    if (next != ',') return false;
                    self.pos += 1;
                }
            },
            '[' => {
                self.pos += 1;
                if (self.peek() == ']') {
                    self.pos += 1;
                    return true;
                }
                while (true) {
                    if (!self.skipValue(depth + 1)) return false;
                    const next = self.peek() orelse return false;
                    if (next == ']') {
                        self.pos += 1;
                        return true;
                    }
                    if (next != ',') return false;
                    self.pos += 1;
                }
            },
            't', 'f' => return self.parseBool() != null,
            'n' => return self.parseNull(),
            '-', '0'...'9' => {
                if (self.s[self.pos] == '-') self.pos += 1;
                const d0 = self.pos;
                while (self.pos < self.s.len and self.s[self.pos] >= '0' and self.s[self.pos] <= '9') self.pos += 1;
                if (self.pos == d0) return false;
                if (self.pos < self.s.len and self.s[self.pos] == '.') {
                    self.pos += 1;
                    const f0 = self.pos;
                    while (self.pos < self.s.len and self.s[self.pos] >= '0' and self.s[self.pos] <= '9') self.pos += 1;
                    if (self.pos == f0) return false;
                }
                if (self.pos < self.s.len and (self.s[self.pos] == 'e' or self.s[self.pos] == 'E')) {
                    self.pos += 1;
                    if (self.pos < self.s.len and (self.s[self.pos] == '+' or self.s[self.pos] == '-')) self.pos += 1;
                    const e0 = self.pos;
                    while (self.pos < self.s.len and self.s[self.pos] >= '0' and self.s[self.pos] <= '9') self.pos += 1;
                    if (self.pos == e0) return false;
                }
                return true;
            },
            else => return false,
        }
    }

    fn parseStringArray(self: *Parser) ?[][]u8 {
        if (self.peek() != '[') return null;
        self.pos += 1;
        if (self.peek() == ']') {
            self.pos += 1;
            return &.{};
        }
        var list_buf = Buf{};
        var count: usize = 0;
        while (true) {
            const elem = self.parseString() orelse {
                const ptr: [*][]u8 = @ptrCast(@alignCast(list_buf.data.ptr));
                for (0..count) |i| common.osFree(ptr[i]);
                list_buf.deinit();
                return null;
            };
            list_buf.ensure(@sizeOf([]u8));
            const slot: *[]u8 = @ptrCast(@alignCast(list_buf.data.ptr + list_buf.len));
            slot.* = elem;
            list_buf.len += @sizeOf([]u8);
            count += 1;
            const next = self.peek() orelse {
                const ptr: [*][]u8 = @ptrCast(@alignCast(list_buf.data.ptr));
                for (0..count) |i| common.osFree(ptr[i]);
                list_buf.deinit();
                return null;
            };
            if (next == ']') {
                self.pos += 1;
                defer list_buf.deinit();
                const exact_raw = common.osAlloc(count * @sizeOf([]u8));
                @memcpy(exact_raw, list_buf.data[0 .. count * @sizeOf([]u8)]);
                const ptr: [*][]u8 = @ptrCast(@alignCast(exact_raw.ptr));
                return ptr[0..count];
            }
            if (next != ',') {
                const ptr: [*][]u8 = @ptrCast(@alignCast(list_buf.data.ptr));
                for (0..count) |i| common.osFree(ptr[i]);
                list_buf.deinit();
                return null;
            }
            self.pos += 1;
        }
    }
};

pub fn parseBatchLine(line: []const u8) BatchParseResult {
    var p = Parser{ .s = line };
    if (p.peek() != '{') return .{ .err = "batch request must be a JSON object" };
    p.pos += 1;

    var item = BatchItem{};
    if (p.peek() != '}') {
        while (true) {
            const key = p.parseString() orelse {
                item.deinit();
                return .{ .err = "invalid JSON object key" };
            };
            defer common.osFree(key);
            if (p.peek() != ':') {
                item.deinit();
                return .{ .err = "expected ':' after JSON key" };
            }
            p.pos += 1;

            if (std.mem.eql(u8, key, "id")) {
                if (p.parseNull()) {
                    if (item.id) |old| common.osFree(old);
                    item.id = null;
                } else if (p.parseString()) |v| {
                    if (item.id) |old| common.osFree(old);
                    item.id = v;
                } else {
                    item.deinit();
                    return .{ .err = "field 'id' must be a string or null" };
                }
            } else if (std.mem.eql(u8, key, "code")) {
                if (p.parseNull()) {
                    if (item.code) |old| common.osFree(old);
                    item.code = null;
                } else if (p.parseString()) |v| {
                    if (item.code) |old| common.osFree(old);
                    item.code = v;
                } else {
                    item.deinit();
                    return .{ .err = "field 'code' must be a string" };
                }
            } else if (std.mem.eql(u8, key, "file")) {
                if (p.parseNull()) {
                    if (item.file) |old| common.osFree(old);
                    item.file = null;
                } else if (p.parseString()) |v| {
                    if (item.file) |old| common.osFree(old);
                    item.file = v;
                } else {
                    item.deinit();
                    return .{ .err = "field 'file' must be a string" };
                }
            } else if (std.mem.eql(u8, key, "args")) {
                if (p.parseNull()) {
                    for (item.args) |a| common.osFree(a);
                    if (item.args.len > 0) {
                        const ap: [*]u8 = @ptrCast(item.args.ptr);
                        common.osFree(ap[0 .. item.args.len * @sizeOf([]u8)]);
                    }
                    item.args = &.{};
                } else if (p.parseStringArray()) |arr| {
                    for (item.args) |a| common.osFree(a);
                    if (item.args.len > 0) {
                        const ap: [*]u8 = @ptrCast(item.args.ptr);
                        common.osFree(ap[0 .. item.args.len * @sizeOf([]u8)]);
                    }
                    item.args = arr;
                } else {
                    item.deinit();
                    return .{ .err = "field 'args' must be an array of strings" };
                }
            } else if (std.mem.eql(u8, key, "cwd")) {
                if (p.parseNull()) {
                    if (item.cwd) |old| common.osFree(old);
                    item.cwd = null;
                } else if (p.parseString()) |v| {
                    if (item.cwd) |old| common.osFree(old);
                    item.cwd = v;
                } else {
                    item.deinit();
                    return .{ .err = "field 'cwd' must be a string" };
                }
            } else if (std.mem.eql(u8, key, "session")) {
                if (p.parseNull()) {
                    if (item.session) |old| common.osFree(old);
                    item.session = null;
                } else if (p.parseString()) |v| {
                    if (common.isBlank(v)) {
                        common.osFree(v);
                        item.deinit();
                        return .{ .err = "field 'session' must be non-empty" };
                    }
                    if (item.session) |old| common.osFree(old);
                    item.session = v;
                } else {
                    item.deinit();
                    return .{ .err = "field 'session' must be a string" };
                }
            } else if (std.mem.eql(u8, key, "reset")) {
                if (p.parseNull()) {
                    item.reset = null;
                } else if (p.parseBool()) |b| {
                    item.reset = b;
                } else {
                    item.deinit();
                    return .{ .err = "field 'reset' must be a boolean" };
                }
            } else if (std.mem.eql(u8, key, "replayable")) {
                if (p.parseNull()) {
                    item.replayable = null;
                } else if (p.parseBool()) |b| {
                    item.replayable = b;
                } else {
                    item.deinit();
                    return .{ .err = "field 'replayable' must be a boolean" };
                }
            } else if (std.mem.eql(u8, key, "timeoutMs")) {
                if (p.parseNull()) {
                    item.timeout_ms = null;
                } else if (p.parseInt()) |v| {
                    if (v <= 0) {
                        item.deinit();
                        return .{ .err = "field 'timeoutMs' must be > 0" };
                    }
                    item.timeout_ms = v;
                } else {
                    item.deinit();
                    return .{ .err = "field 'timeoutMs' must be a positive integer" };
                }
            } else if (std.mem.eql(u8, key, "noPrelude")) {
                if (p.parseNull()) {
                    item.no_prelude = null;
                } else if (p.parseBool()) |b| {
                    item.no_prelude = b;
                } else {
                    item.deinit();
                    return .{ .err = "field 'noPrelude' must be a boolean" };
                }
            } else if (std.mem.eql(u8, key, "prelude")) {
                if (p.parseNull()) {
                    if (item.prelude) |old| common.osFree(old);
                    item.prelude = null;
                } else if (p.parseString()) |v| {
                    if (common.isBlank(v)) {
                        common.osFree(v);
                        item.deinit();
                        return .{ .err = "field 'prelude' must be non-empty" };
                    }
                    if (item.prelude) |old| common.osFree(old);
                    item.prelude = v;
                } else {
                    item.deinit();
                    return .{ .err = "field 'prelude' must be a string" };
                }
            } else {
                var unknown = Buf{};
                unknown.bytes("unknown batch field: ");
                unknown.bytes(key);
                item.deinit();
                return .{ .owned_err = unknown };
            }

            const next = p.peek() orelse {
                item.deinit();
                return .{ .err = "unterminated JSON object" };
            };
            if (next == '}') {
                p.pos += 1;
                break;
            }
            if (next != ',') {
                item.deinit();
                return .{ .err = "expected ',' or '}' in JSON object" };
            }
            p.pos += 1;
        }
    } else {
        p.pos += 1;
    }

    if (p.peek() != null) {
        item.deinit();
        return .{ .err = "trailing characters after JSON object" };
    }
    if (item.code != null and item.file != null) {
        item.deinit();
        return .{ .err = "batch request cannot specify both 'code' and 'file'" };
    }
    if (item.code == null and item.file == null) {
        item.deinit();
        return .{ .err = "batch request requires either 'code' or 'file'" };
    }
    return .{ .ok = item };
}
