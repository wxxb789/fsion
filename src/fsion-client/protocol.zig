const std = @import("std");
const common = @import("common.zig");
const Buf = common.Buf;

pub const Diagnostic = struct {
    code: []const u8,
    number: i32,
    severity: []const u8,
    message: []const u8,
    file: []const u8,
    start_line: i32,
    start_column: i32,
    end_line: i32,
    end_column: i32,
};

pub const ExecutionResult = struct {
    exit_code: i32,
    stdout: []const u8,
    stderr: []const u8,
    timed_out: bool,
    diagnostics: []const Diagnostic,
};

pub const StatusInfo = struct {
    pid: i32,
    endpoint: []const u8,
    uptime_ms: i64,
    idle_ms: i64,
    executed: i32,
    warm: bool,
    protocol_version: i32,
    target_framework: []const u8,
    build_fingerprint: []const u8,
    pool_size: i32,
    idle_ttl_minutes: f64,
    session_ttl_minutes: f64,
    generation_id: []const u8,
    warm_target: i32,
    warm_max: i32,
};

pub const Response = union(enum) {
    executed: ExecutionResult,
    status: StatusInfo,
    shutting_down,
    pong,
    failure: []const u8,
    stdin_read_request: i32,
    stdout_chunk: []const u8,
    stderr_chunk: []const u8,
    invalid,
};

pub fn buildGetStatusFrame(version: i32) Buf {
    var b = Buf{};
    b.i32Le(0);
    b.i32Le(version);
    b.u8Val(2); // GetStatus
    b.patchFrameLen();
    return b;
}

pub fn buildShutdownFrame(version: i32) Buf {
    var b = Buf{};
    b.i32Le(0);
    b.i32Le(version);
    b.u8Val(3); // Shutdown
    b.patchFrameLen();
    return b;
}

pub fn buildStdinChunkFrame(data: []const u8, eof: bool) Buf {
    var b = Buf{};
    b.i32Le(0);
    b.i32Le(common.PROTOCOL_VERSION);
    b.u8Val(6); // StdinChunk
    b.u8Val(if (eof) 1 else 0);
    b.i32Le(@intCast(data.len));
    if (data.len > 0) b.bytes(data);
    b.patchFrameLen();
    return b;
}

fn utf8Field(body: []const u8, off: *usize) ?[]const u8 {
    const value = common.rdStr(body, off) orelse return null;
    if (!std.unicode.utf8ValidateSlice(value)) return null;
    return value;
}

/// Parses a protocol response payload (slices reference `body`; diagnostics array is heap-allocated if non-empty).
pub fn parseResponse(body: []const u8, diag_alloc_out: *[]Diagnostic) Response {
    diag_alloc_out.* = &.{};
    var off: usize = 0;
    const ver = common.rdI32(body, &off) orelse return .invalid;
    const kind = common.rdU8(body, &off) orelse return .invalid;

    // Control and error frames are decoded regardless of wire version (parity with Fsion.Protocol.parseResponse).
    if (kind == 12) {
        const pid = common.rdI32(body, &off) orelse return .invalid;
        const endpoint = utf8Field(body, &off) orelse return .invalid;
        const uptime_ms = common.rdI64(body, &off) orelse return .invalid;
        const idle_ms = common.rdI64(body, &off) orelse return .invalid;
        const executed = common.rdI32(body, &off) orelse return .invalid;
        const warm = common.rdBool(body, &off) orelse return .invalid;
        var proto_ver: i32 = ver;
        var tfm: []const u8 = "";
        var fp: []const u8 = "";
        var pool_size: i32 = 0;
        var idle_ttl: f64 = 0.0;
        var session_ttl: f64 = 0.0;
        var gen_id: []const u8 = "";
        if (off < body.len) {
            proto_ver = common.rdI32(body, &off) orelse return .invalid;
            tfm = utf8Field(body, &off) orelse return .invalid;
            fp = utf8Field(body, &off) orelse return .invalid;
            pool_size = common.rdI32(body, &off) orelse return .invalid;
            idle_ttl = common.rdF64(body, &off) orelse return .invalid;
            session_ttl = common.rdF64(body, &off) orelse return .invalid;
            if (off < body.len) {
                gen_id = utf8Field(body, &off) orelse return .invalid;
            }
        }
        var warm_target: i32 = pool_size;
        var warm_max: i32 = pool_size;
        if (off + 8 <= body.len) {
            warm_target = common.rdI32(body, &off) orelse return .invalid;
            warm_max = common.rdI32(body, &off) orelse return .invalid;
        }
        return .{ .status = .{
            .pid = pid,
            .endpoint = endpoint,
            .uptime_ms = uptime_ms,
            .idle_ms = idle_ms,
            .executed = executed,
            .warm = warm,
            .protocol_version = proto_ver,
            .target_framework = tfm,
            .build_fingerprint = fp,
            .pool_size = pool_size,
            .idle_ttl_minutes = idle_ttl,
            .session_ttl_minutes = session_ttl,
            .generation_id = gen_id,
            .warm_target = warm_target,
            .warm_max = warm_max,
        } };
    }
    if (kind == 13) {
        if (off != body.len) return .invalid;
        return .shutting_down;
    }
    if (kind == 15) {
        const msg = utf8Field(body, &off) orelse return .invalid;
        if (off != body.len) return .invalid;
        return .{ .failure = msg };
    }

    if (ver != common.PROTOCOL_VERSION) return .invalid;

    if (kind == 14) {
        if (off != body.len) return .invalid;
        return .pong;
    }
    if (kind == 17) {
        const max_bytes = common.rdI32(body, &off) orelse return .invalid;
        if (off != body.len) return .invalid;
        return .{ .stdin_read_request = max_bytes };
    }
    if (kind == 18 or kind == 19) {
        const len = common.rdI32(body, &off) orelse return .invalid;
        if (len < 0 or len > common.MAX_FRAME_LENGTH) return .invalid;
        const size: usize = @intCast(len);
        if (off + size != body.len) return .invalid;
        const data = body[off .. off + size];
        if (kind == 18) return .{ .stdout_chunk = data };
        return .{ .stderr_chunk = data };
    }
    if (kind == 11) {
        const exit_code = common.rdI32(body, &off) orelse return .invalid;
        const stdout_s = utf8Field(body, &off) orelse return .invalid;
        const stderr_s = utf8Field(body, &off) orelse return .invalid;
        const timed_out = common.rdBool(body, &off) orelse return .invalid;
        const diag_count_i = common.rdI32(body, &off) orelse return .invalid;
        if (diag_count_i < 0 or diag_count_i > common.MAX_DIAGNOSTIC_COUNT) return .invalid;
        const diag_count: usize = @intCast(diag_count_i);
        var diags: []Diagnostic = &.{};
        if (diag_count > 0) {
            const raw = common.osAlloc(diag_count * @sizeOf(Diagnostic));
            const ptr: [*]Diagnostic = @ptrCast(@alignCast(raw.ptr));
            diags = ptr[0..diag_count];
            for (0..diag_count) |idx| {
                const code = utf8Field(body, &off) orelse {
                    common.osFree(raw);
                    return .invalid;
                };
                const number = common.rdI32(body, &off) orelse {
                    common.osFree(raw);
                    return .invalid;
                };
                const severity = utf8Field(body, &off) orelse {
                    common.osFree(raw);
                    return .invalid;
                };
                const message = utf8Field(body, &off) orelse {
                    common.osFree(raw);
                    return .invalid;
                };
                const file = utf8Field(body, &off) orelse {
                    common.osFree(raw);
                    return .invalid;
                };
                const start_line = common.rdI32(body, &off) orelse {
                    common.osFree(raw);
                    return .invalid;
                };
                const start_col = common.rdI32(body, &off) orelse {
                    common.osFree(raw);
                    return .invalid;
                };
                const end_line = common.rdI32(body, &off) orelse {
                    common.osFree(raw);
                    return .invalid;
                };
                const end_col = common.rdI32(body, &off) orelse {
                    common.osFree(raw);
                    return .invalid;
                };
                diags[idx] = .{
                    .code = code,
                    .number = number,
                    .severity = severity,
                    .message = message,
                    .file = file,
                    .start_line = start_line,
                    .start_column = start_col,
                    .end_line = end_line,
                    .end_column = end_col,
                };
            }
            diag_alloc_out.* = diags;
        }
        if (off != body.len) {
            if (diags.len > 0) freeDiagnostics(diags);
            diag_alloc_out.* = &.{};
            return .invalid;
        }
        return .{ .executed = .{
            .exit_code = exit_code,
            .stdout = stdout_s,
            .stderr = stderr_s,
            .timed_out = timed_out,
            .diagnostics = diags,
        } };
    }
    return .invalid;
}

pub fn freeDiagnostics(diags: []Diagnostic) void {
    if (diags.len == 0) return;
    const byte_ptr: [*]u8 = @ptrCast(diags.ptr);
    common.osFree(byte_ptr[0 .. diags.len * @sizeOf(Diagnostic)]);
}

fn appendI64(b: *Buf, value: i64) void {
    var tmp: [8]u8 = undefined;
    std.mem.writeInt(i64, &tmp, value, .little);
    b.bytes(&tmp);
}

fn appendF64(b: *Buf, value: f64) void {
    var tmp: [8]u8 = undefined;
    std.mem.writeInt(u64, &tmp, @bitCast(value), .little);
    b.bytes(&tmp);
}

fn buildStatusBody(version: i32, pool_size: i32, warm_target: ?i32, warm_max: ?i32, trailing: []const u8) Buf {
    var b = Buf{};
    b.i32Le(version);
    b.u8Val(12);
    b.i32Le(42);
    b.str("endpoint");
    appendI64(&b, 1000);
    appendI64(&b, 2000);
    b.i32Le(3);
    b.u8Val(1);
    b.i32Le(version);
    b.str("net10.0");
    b.str("p8-test");
    b.i32Le(pool_size);
    appendF64(&b, 30.0);
    appendF64(&b, 15.0);
    b.str("generation");
    if (warm_target) |target| {
        b.i32Le(target);
    }
    if (warm_max) |max| {
        b.i32Le(max);
    }
    b.bytes(trailing);
    return b;
}

test "legacy status without warm fields falls back to pool size" {
    var body = buildStatusBody(7, 4, null, null, &.{});
    defer body.deinit();
    var diags: []Diagnostic = &.{};
    const response = parseResponse(body.slice(), &diags);
    try std.testing.expectEqual(@as(usize, 0), diags.len);
    switch (response) {
        .status => |status| {
            try std.testing.expectEqual(@as(i32, 7), status.protocol_version);
            try std.testing.expectEqual(@as(i32, 4), status.pool_size);
            try std.testing.expectEqual(@as(i32, 4), status.warm_target);
            try std.testing.expectEqual(@as(i32, 4), status.warm_max);
        },
        else => return error.TestUnexpectedResult,
    }
}

test "status reads warm pair together and ignores trailing extension bytes" {
    var extended = buildStatusBody(8, 4, 2, 3, &.{ 0xAA, 0xBB });
    defer extended.deinit();
    var diags: []Diagnostic = &.{};
    switch (parseResponse(extended.slice(), &diags)) {
        .status => |status| {
            try std.testing.expectEqual(@as(i32, 2), status.warm_target);
            try std.testing.expectEqual(@as(i32, 3), status.warm_max);
        },
        else => return error.TestUnexpectedResult,
    }
    try std.testing.expectEqual(@as(usize, 0), diags.len);

    var half = buildStatusBody(8, 4, 2, null, &.{});
    defer half.deinit();
    switch (parseResponse(half.slice(), &diags)) {
        .status => |status| {
            try std.testing.expectEqual(@as(i32, 4), status.pool_size);
            try std.testing.expectEqual(@as(i32, 4), status.warm_target);
            try std.testing.expectEqual(@as(i32, 4), status.warm_max);
        },
        else => return error.TestUnexpectedResult,
    }
    try std.testing.expectEqual(@as(usize, 0), diags.len);
}
