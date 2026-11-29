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

pub fn formatExecutionResult(out: *Buf, elapsed_ms: f64, res: protocol.ExecutionResult) void {
    out.bytes("{\"exitCode\":");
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
