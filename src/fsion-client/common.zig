const std = @import("std");
const builtin = @import("builtin");

pub const is_windows = builtin.os.tag == .windows;
pub const is_linux = builtin.os.tag == .linux;
pub const is_macos = builtin.os.tag == .macos;

pub const PROTOCOL_VERSION: i32 = 7;
pub const VERSION_STR = "0.1.0";
pub const DEFAULT_POOL_SIZE: i32 = 4;
pub const DEFAULT_IDLE_TTL_MINUTES: f64 = 30.0;
pub const DEFAULT_SESSION_TTL_MINUTES: f64 = 15.0;
pub const MIN_TTL_MINUTES: f64 = 0.001;
pub const MAX_TTL_MINUTES: f64 = 5_256_000.0;
pub const MAX_FRAME_LENGTH: i32 = 64 * 1024 * 1024;
pub const MAX_DIAGNOSTIC_COUNT: i32 = 100000;
pub const TIMEOUT_EXIT_CODE: i32 = 124;

pub const NEWLINE: []const u8 = if (is_windows) "\r\n" else "\n";

const win_alloc = if (is_windows) struct {
    const HANDLE = *anyopaque;
    extern "kernel32" fn GetProcessHeap() callconv(.winapi) ?HANDLE;
    extern "kernel32" fn HeapAlloc(hHeap: HANDLE, dwFlags: u32, dwBytes: usize) callconv(.winapi) ?[*]u8;
    extern "kernel32" fn HeapReAlloc(hHeap: HANDLE, dwFlags: u32, lpMem: [*]u8, dwBytes: usize) callconv(.winapi) ?[*]u8;
    extern "kernel32" fn HeapFree(hHeap: HANDLE, dwFlags: u32, lpMem: [*]u8) callconv(.winapi) i32;
    extern "kernel32" fn ExitProcess(uExitCode: u32) callconv(.winapi) noreturn;

    var cached_heap: ?HANDLE = null;
    fn getHeap() HANDLE {
        if (cached_heap) |h| return h;
        const h = GetProcessHeap() orelse ExitProcess(1);
        cached_heap = h;
        return h;
    }
} else struct {};

pub fn osExit(code: i32) noreturn {
    if (is_windows) {
        win_alloc.ExitProcess(@bitCast(code));
    } else if (is_linux) {
        std.os.linux.exit_group(code & 0xff);
    } else {
        std.c._exit(code & 0xff);
    }
}

pub fn osAlloc(n: usize) []u8 {
    const sz = if (n == 0) 1 else n;
    if (is_windows) {
        const ptr = win_alloc.HeapAlloc(win_alloc.getHeap(), 0, sz) orelse osExit(1);
        return ptr[0..sz];
    } else {
        return std.heap.page_allocator.alloc(u8, sz) catch osExit(1);
    }
}

pub fn osRealloc(old: []u8, n: usize) []u8 {
    const sz = if (n == 0) 1 else n;
    if (is_windows) {
        if (old.len == 0) return osAlloc(sz);
        const ptr = win_alloc.HeapReAlloc(win_alloc.getHeap(), 0, old.ptr, sz) orelse osExit(1);
        return ptr[0..sz];
    } else {
        if (old.len == 0) return osAlloc(sz);
        return std.heap.page_allocator.realloc(old, sz) catch osExit(1);
    }
}

pub fn osFree(mem: []u8) void {
    if (mem.len == 0) return;
    if (is_windows) {
        _ = win_alloc.HeapFree(win_alloc.getHeap(), 0, mem.ptr);
    } else {
        std.heap.page_allocator.free(mem);
    }
}

pub fn dupBytes(s: []const u8) []u8 {
    const out = osAlloc(s.len);
    if (s.len > 0) @memcpy(out[0..s.len], s);
    return out[0..s.len];
}

pub const Buf = struct {
    data: []u8 = &.{},
    len: usize = 0,

    pub fn deinit(self: *Buf) void {
        if (self.data.len > 0) osFree(self.data);
        self.data = &.{};
        self.len = 0;
    }

    pub fn slice(self: *const Buf) []const u8 {
        return self.data[0..self.len];
    }

    pub fn ensure(self: *Buf, extra: usize) void {
        const needed = self.len + extra;
        if (needed <= self.data.len) return;
        var cap: usize = if (self.data.len == 0) 4096 else self.data.len * 2;
        while (cap < needed) cap *= 2;
        self.data = osRealloc(self.data, cap);
    }

    pub fn u8Val(self: *Buf, v: u8) void {
        self.ensure(1);
        self.data[self.len] = v;
        self.len += 1;
    }

    pub fn bytes(self: *Buf, s: []const u8) void {
        if (s.len == 0) return;
        self.ensure(s.len);
        @memcpy(self.data[self.len .. self.len + s.len], s);
        self.len += s.len;
    }

    pub fn i32Le(self: *Buf, v: i32) void {
        self.ensure(4);
        std.mem.writeInt(i32, self.data[self.len..][0..4], v, .little);
        self.len += 4;
    }

    pub fn varU32(self: *Buf, v_in: usize) void {
        var v: u32 = @intCast(v_in);
        while (v >= 0x80) {
            self.u8Val(@intCast((v & 0x7f) | 0x80));
            v >>= 7;
        }
        self.u8Val(@intCast(v));
    }

    pub fn str(self: *Buf, s: []const u8) void {
        self.varU32(s.len);
        self.bytes(s);
    }

    pub fn patchFrameLen(self: *Buf) void {
        const payload_len: i32 = @intCast(self.len - 4);
        std.mem.writeInt(i32, self.data[0..4], payload_len, .little);
    }

    pub fn appendU64(self: *Buf, val: u64) void {
        var tmp: [24]u8 = undefined;
        self.bytes(formatU64(val, &tmp));
    }

    pub fn appendI64(self: *Buf, val: i64) void {
        if (val < 0) {
            self.u8Val('-');
            const abs_u: u64 = @bitCast(-%val);
            self.appendU64(abs_u);
        } else {
            self.appendU64(@intCast(val));
        }
    }

    pub fn appendFloatCompact(self: *Buf, val: f64) void {
        if (std.math.isNan(val) or std.math.isInf(val)) {
            self.bytes("0");
            return;
        }
        var v = val;
        if (v < 0) {
            self.u8Val('-');
            v = -v;
        }
        // Format with up to 4 decimal places, trimming trailing zeros (matches InvariantCulture for TTLs & elapsedMs).
        const scaled_f = @round(v * 10000.0);
        const scaled: u64 = if (scaled_f >= @as(f64, @floatFromInt(std.math.maxInt(u64))))
            std.math.maxInt(u64)
        else
            @intFromFloat(scaled_f);
        const int_part = scaled / 10000;
        const frac_part = scaled % 10000;
        self.appendU64(int_part);
        if (frac_part > 0) {
            self.u8Val('.');
            var fbuf: [4]u8 = .{
                @intCast('0' + ((frac_part / 1000) % 10)),
                @intCast('0' + ((frac_part / 100) % 10)),
                @intCast('0' + ((frac_part / 10) % 10)),
                @intCast('0' + (frac_part % 10)),
            };
            var flen: usize = 4;
            while (flen > 1 and fbuf[flen - 1] == '0') flen -= 1;
            self.bytes(fbuf[0..flen]);
        }
    }
};

pub fn rdU8(p: []const u8, off: *usize) ?u8 {
    if (off.* + 1 > p.len) return null;
    const v = p[off.*];
    off.* += 1;
    return v;
}

pub fn rdI32(p: []const u8, off: *usize) ?i32 {
    if (off.* + 4 > p.len) return null;
    const v = std.mem.readInt(i32, p[off.*..][0..4], .little);
    off.* += 4;
    return v;
}

pub fn rdI64(p: []const u8, off: *usize) ?i64 {
    if (off.* + 8 > p.len) return null;
    const v = std.mem.readInt(i64, p[off.*..][0..8], .little);
    off.* += 8;
    return v;
}

pub fn rdF64(p: []const u8, off: *usize) ?f64 {
    if (off.* + 8 > p.len) return null;
    const bits = std.mem.readInt(u64, p[off.*..][0..8], .little);
    off.* += 8;
    return @bitCast(bits);
}

pub fn rdVarU32(p: []const u8, off: *usize) ?u32 {
    var result: u32 = 0;
    var shift: u5 = 0;
    var i: usize = 0;
    while (i < 5) : (i += 1) {
        const b = rdU8(p, off) orelse return null;
        result |= (@as(u32, b & 0x7f) << shift);
        if ((b & 0x80) == 0) return result;
        if (shift >= 28) return null;
        shift += 7;
    }
    return null;
}

pub fn rdStr(p: []const u8, off: *usize) ?[]const u8 {
    const n = rdVarU32(p, off) orelse return null;
    if (off.* + n > p.len) return null;
    const s = p[off.* .. off.* + n];
    off.* += n;
    return s;
}

pub fn formatU64(val: u64, buf: []u8) []const u8 {
    if (val == 0) {
        buf[0] = '0';
        return buf[0..1];
    }
    var v = val;
    var idx: usize = buf.len;
    while (v > 0) {
        idx -= 1;
        buf[idx] = @intCast('0' + (v % 10));
        v /= 10;
    }
    return buf[idx..];
}

pub fn formatHexLower(bytes_in: []const u8, out: []u8) []const u8 {
    const hex = "0123456789abcdef";
    for (bytes_in, 0..) |b, i| {
        out[i * 2] = hex[b >> 4];
        out[i * 2 + 1] = hex[b & 0x0f];
    }
    return out[0 .. bytes_in.len * 2];
}

pub fn sanitizeChar(c: u8) u8 {
    if ((c >= 'a' and c <= 'z') or (c >= 'A' and c <= 'Z') or (c >= '0' and c <= '9') or c == '-' or c == '_' or c == '.') {
        return c;
    }
    return '_';
}

pub fn hasPathSep(s: []const u8) bool {
    for (s) |c| {
        if (c == '\\' or c == '/') return true;
    }
    return false;
}

pub fn isBlank(s: []const u8) bool {
    for (s) |c| {
        if (c != ' ' and c != '\t' and c != '\r' and c != '\n') return false;
    }
    return true;
}

pub fn containsAsciiIgnoreCase(haystack: []const u8, needle: []const u8) bool {
    if (needle.len == 0) return true;
    if (needle.len > haystack.len) return false;
    var i: usize = 0;
    while (i + needle.len <= haystack.len) : (i += 1) {
        var matched = true;
        for (0..needle.len) |j| {
            const a = std.ascii.toLower(haystack[i + j]);
            const b = std.ascii.toLower(needle[j]);
            if (a != b) {
                matched = false;
                break;
            }
        }
        if (matched) return true;
    }
    return false;
}

pub fn parseI32(s: []const u8) ?i32 {
    return std.fmt.parseInt(i32, std.mem.trim(u8, s, " \t\r\n"), 10) catch null;
}

pub fn parseF64(s: []const u8) ?f64 {
    const v = std.fmt.parseFloat(f64, std.mem.trim(u8, s, " \t\r\n")) catch return null;
    if (std.math.isNan(v) or std.math.isInf(v)) return null;
    return v;
}

pub fn isValidTtlMinutes(v: f64) bool {
    return std.math.isFinite(v) and v >= MIN_TTL_MINUTES;
}

pub fn clampTtlMinutes(v: f64) f64 {
    return @min(v, MAX_TTL_MINUTES);
}

pub fn rdBool(p: []const u8, off: *usize) ?bool {
    const v = rdU8(p, off) orelse return null;
    return switch (v) {
        0 => false,
        1 => true,
        else => null,
    };
}
