const std = @import("std");
const common = @import("common.zig");
const protocol = @import("protocol.zig");
const posix = @import("posix.zig");
const is_linux = common.is_linux;

pub const ReadStatus = enum { ok, eof, eof_at_start, timed_out };

extern "c" fn recv(fd: i32, buf: [*]u8, len: usize, flags: i32) isize;

// One outstanding stdin pull; reads stay on the evaluation thread, so no pump
// thread and no cross-thread buffer ownership is needed on POSIX.
pub const StdinPending = struct {
    bytes: usize = 0,

    pub fn request(self: *StdinPending, max_bytes: usize) bool {
        self.bytes = max_bytes;
        return true;
    }

    pub fn stop(self: *StdinPending) void {
        _ = self;
    }
};

// Owns the connected fd, one reusable response buffer, and every read/write of
// the request-response stream (including stdin StdinChunk writes).
pub const Connection = struct {
    fd: i32,
    resp_buf: []u8 = &.{},
    frame_len: usize = 0,

    pub fn init(fd: i32) Connection {
        return .{ .fd = fd };
    }

    pub fn deinit(self: *Connection) void {
        if (self.resp_buf.len > 0) common.osFree(self.resp_buf);
        self.resp_buf = &.{};
        posix.closeFd(self.fd);
    }

    pub fn isAlive(self: *Connection) bool {
        var pfd = [1]std.posix.pollfd{.{
            .fd = self.fd,
            .events = std.posix.POLL.IN,
            .revents = 0,
        }};
        while (true) {
            const rc: isize = if (is_linux)
                @bitCast(std.os.linux.poll(&pfd, 1, 0))
            else
                std.c.poll(&pfd, 1, 0);
            if (rc < 0) {
                if (posix.isEintr(rc)) continue;
                return false;
            }
            if (rc == 0) return true;
            if ((pfd[0].revents & (std.posix.POLL.ERR | std.posix.POLL.HUP | std.posix.POLL.NVAL)) != 0) {
                return false;
            }
            if ((pfd[0].revents & std.posix.POLL.IN) != 0) {
                var peek_byte: [1]u8 = undefined;
                while (true) {
                    const prc: isize = if (is_linux)
                        @bitCast(std.os.linux.recvfrom(
                            self.fd,
                            &peek_byte,
                            1,
                            std.os.linux.MSG.PEEK | std.os.linux.MSG.DONTWAIT,
                            null,
                            null,
                        ))
                    else
                        recv(self.fd, &peek_byte, 1, std.c.MSG.PEEK | std.c.MSG.DONTWAIT);
                    if (prc < 0) {
                        if (posix.isEintr(prc)) continue;
                        return false;
                    }
                    return prc > 0;
                }
            }
            return true;
        }
    }

    pub fn writeAll(self: *Connection, data: []const u8) bool {
        if (is_linux) {
            var off: usize = 0;
            while (off < data.len) {
                const rc: isize = @bitCast(std.os.linux.sendto(
                    self.fd,
                    data.ptr + off,
                    data.len - off,
                    std.os.linux.MSG.NOSIGNAL,
                    null,
                    0,
                ));
                if (rc <= 0) {
                    if (rc == -4) continue; // EINTR
                    return false;
                }
                off += @intCast(rc);
            }
            return true;
        }
        return posix.writeFd(self.fd, data);
    }

    pub fn readFrame(self: *Connection, deadline_ns: ?i64, stdin: ?*StdinPending) ReadStatus {
        var hdr: [4]u8 = undefined;
        const hst = self.readExact(&hdr, deadline_ns, stdin, true);
        if (hst != .ok) return hst;
        const plen = std.mem.readInt(i32, &hdr, .little);
        if (plen <= 0 or plen > common.MAX_FRAME_LENGTH) return .eof;
        self.frame_len = @intCast(plen);
        if (self.resp_buf.len < self.frame_len) {
            if (self.resp_buf.len > 0) common.osFree(self.resp_buf);
            self.resp_buf = common.osAlloc(self.frame_len);
        }
        return self.readExact(self.resp_buf[0..self.frame_len], deadline_ns, stdin, false);
    }

    pub fn frameData(self: *Connection) []u8 {
        return self.resp_buf[0..self.frame_len];
    }

    pub fn detachFrame(self: *Connection) []u8 {
        const buf = self.resp_buf;
        self.resp_buf = &.{};
        self.frame_len = 0;
        return buf;
    }

    fn readExact(self: *Connection, dst: []u8, deadline_ns: ?i64, stdin: ?*StdinPending, allow_first_byte_eof: bool) ReadStatus {
        var off: usize = 0;
        while (off < dst.len) {
            if (stdin) |pending| {
                if (pending.bytes > 0) {
                    const ready = pollConnOrStdin(self.fd, true, deadline_ns);
                    if ((ready & 4) != 0) return .timed_out;
                    if (ready == 0) return .eof;
                    if ((ready & 2) != 0 and (ready & 1) == 0) {
                        const tmp = common.osAlloc(pending.bytes);
                        defer common.osFree(tmp);
                        const rc = posix.readFdSome(0, tmp);
                        const got: usize = if (rc > 0) @intCast(rc) else 0;
                        var chunk = protocol.buildStdinChunkFrame(tmp[0..got], got == 0);
                        defer chunk.deinit();
                        pending.bytes = 0;
                        if (!self.writeAll(chunk.slice())) return .eof;
                        continue;
                    }
                }
            }
            if (deadline_ns) |dl| {
                const mask = pollConnOrStdin(self.fd, false, dl);
                if ((mask & 4) != 0) return .timed_out;
                if ((mask & 1) == 0) return .eof;
            }
            const rc = posix.readFdSome(self.fd, dst[off..]);
            if (rc <= 0) return if (allow_first_byte_eof and off == 0) .eof_at_start else .eof;
            off += @intCast(rc);
        }
        return .ok;
    }
};

pub fn pollConnOrStdin(conn_fd: i32, stdin_pending: bool, deadline_ns: ?i64) u32 {
    const nfds: usize = if (stdin_pending) 2 else 1;
    while (true) {
        var fds: [2]std.posix.pollfd = .{
            .{ .fd = conn_fd, .events = std.posix.POLL.IN, .revents = 0 },
            .{ .fd = 0, .events = std.posix.POLL.IN, .revents = 0 },
        };
        var timeout_ms: i32 = -1;
        if (deadline_ns) |dl| {
            const rem_ns = dl - posix.nowNs();
            if (rem_ns <= 0) return 4; // timeout bit
            timeout_ms = @intCast(@min(@divTrunc(rem_ns + 999_999, 1_000_000), 0x7FFFFFFF));
        }
        const rc: isize = if (is_linux)
            @bitCast(std.os.linux.poll(&fds, @intCast(nfds), timeout_ms))
        else
            std.c.poll(&fds, @intCast(nfds), timeout_ms);
        if (rc == 0) return 4; // timeout
        if (rc < 0) {
            if (posix.isEintr(rc)) continue;
            return 0;
        }
        var mask: u32 = 0;
        if (fds[0].revents != 0) mask |= 1;
        if (stdin_pending and fds[1].revents != 0) mask |= 2;
        return mask;
    }
}
