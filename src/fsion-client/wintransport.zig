const std = @import("std");
const common = @import("common.zig");
const protocol = @import("protocol.zig");
const win = @import("win32.zig");

const HANDLE = win.HANDLE;

// Owns the authenticated pipe handle plus one reusable event/OVERLAPPED pair per
// direction. All request writes and response reads flow through this type so no
// helper thread ever borrows the pipe or a caller stack frame.
pub const Connection = struct {
    handle: HANDLE,
    read_ev: HANDLE,
    write_ev: HANDLE,
    read_ov: win.OVERLAPPED,
    write_ov: win.OVERLAPPED,
    hdr: [4]u8 = undefined,
    resp_buf: []u8 = &.{},
    frame_len: usize = 0,

    // Takes ownership of `handle` on success; the caller closes it on null.
    pub fn init(handle: HANDLE) ?Connection {
        const read_ev = win.createAutoEvent() orelse return null;
        const write_ev = win.createAutoEvent() orelse {
            _ = win.CloseHandle(read_ev);
            return null;
        };
        return .{
            .handle = handle,
            .read_ev = read_ev,
            .write_ev = write_ev,
            .read_ov = .{ .hEvent = read_ev },
            .write_ov = .{ .hEvent = write_ev },
        };
    }

    pub fn deinit(self: *Connection) void {
        _ = win.CancelIoEx(self.handle, null);
        _ = win.CloseHandle(self.handle);
        _ = win.CloseHandle(self.read_ev);
        _ = win.CloseHandle(self.write_ev);
        if (self.resp_buf.len > 0) common.osFree(self.resp_buf);
        self.resp_buf = &.{};
    }

    pub fn isAlive(self: *Connection) bool {
        var avail: u32 = 0;
        return win.PeekNamedPipe(self.handle, null, 0, null, &avail, null) != 0;
    }

    pub fn writeAll(self: *Connection, data: []const u8) bool {
        var off: usize = 0;
        while (off < data.len) {
            self.write_ov = .{ .hEvent = self.write_ev };
            var sent: u32 = 0;
            const chunk: u32 = @intCast(@min(data.len - off, 65536));
            const ok = win.WriteFile(self.handle, data.ptr + off, chunk, &sent, &self.write_ov);
            if (ok == 0) {
                if (win.GetLastError() != win.ERROR_IO_PENDING) return false;
                if (win.GetOverlappedResult(self.handle, &self.write_ov, &sent, 1) == 0) {
                    self.cancelAndDrainWrite();
                    return false;
                }
            }
            if (sent == 0) return false;
            off += sent;
        }
        return true;
    }

    pub fn readFrame(self: *Connection, deadline_ns: ?i64, stdin: ?*StdinPump) win.ReadStatus {
        const hst = self.readExact(&self.hdr, deadline_ns, stdin, true);
        if (hst != .ok) return hst;
        const plen = std.mem.readInt(i32, &self.hdr, .little);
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

    fn cancelAndDrainRead(self: *Connection) void {
        _ = win.CancelIoEx(self.handle, &self.read_ov);
        var dummy: u32 = 0;
        _ = win.GetOverlappedResult(self.handle, &self.read_ov, &dummy, 1);
    }

    fn cancelAndDrainWrite(self: *Connection) void {
        _ = win.CancelIoEx(self.handle, &self.write_ov);
        var dummy: u32 = 0;
        _ = win.GetOverlappedResult(self.handle, &self.write_ov, &dummy, 1);
    }

    fn readExact(self: *Connection, dst: []u8, deadline_ns: ?i64, stdin: ?*StdinPump, allow_first_byte_eof: bool) win.ReadStatus {
        var off: usize = 0;
        while (off < dst.len) {
            self.read_ov = .{ .hEvent = self.read_ev };
            var got: u32 = 0;
            const chunk: u32 = @intCast(@min(dst.len - off, 65536));
            const ok = win.ReadFile(self.handle, dst.ptr + off, chunk, &got, &self.read_ov);
            if (ok == 0) {
                if (win.GetLastError() != win.ERROR_IO_PENDING) {
                    return if (allow_first_byte_eof and off == 0) .eof_at_start else .eof;
                }
                while (true) {
                    switch (waitReadable(self.read_ev, deadline_ns, stdin)) {
                        .completed => break,
                        .pump_ready => {
                            const pump = stdin orelse {
                                self.cancelAndDrainRead();
                                return .eof;
                            };
                            if (!servicePump(self, pump)) {
                                self.cancelAndDrainRead();
                                return .eof;
                            }
                        },
                        .timed_out => {
                            self.cancelAndDrainRead();
                            return .timed_out;
                        },
                        .failed => {
                            self.cancelAndDrainRead();
                            return .eof;
                        },
                    }
                }
                if (win.GetOverlappedResult(self.handle, &self.read_ov, &got, 1) == 0) {
                    return if (allow_first_byte_eof and off == 0) .eof_at_start else .eof;
                }
            }
            if (got == 0) {
                return if (allow_first_byte_eof and off == 0) .eof_at_start else .eof;
            }
            off += got;
        }
        return .ok;
    }
};

const WaitOutcome = enum { completed, pump_ready, timed_out, failed };

fn waitReadable(read_ev: HANDLE, deadline_ns: ?i64, stdin: ?*StdinPump) WaitOutcome {
    var wait_ms: u32 = win.INFINITE;
    if (deadline_ns) |dl| {
        const rem_ns = dl - win.nowNs();
        if (rem_ns <= 0) return .timed_out;
        wait_ms = @intCast(@min(@divTrunc(rem_ns + 999_999, 1_000_000), 0x7FFFFFFF));
    }
    const pump_ev: ?HANDLE = if (stdin) |p| p.pendingEvent() else null;
    if (pump_ev) |pe| {
        const handles = [2]HANDLE{ read_ev, pe };
        const rc = win.WaitForMultipleObjects(2, &handles[0], 0, wait_ms);
        if (rc == win.WAIT_OBJECT_0) return .completed;
        if (rc == win.WAIT_OBJECT_0 + 1) return .pump_ready;
        if (rc == win.WAIT_TIMEOUT) return .timed_out;
        return .failed;
    }
    const rc = win.WaitForSingleObject(read_ev, wait_ms);
    if (rc == win.WAIT_OBJECT_0) return .completed;
    if (rc == win.WAIT_TIMEOUT) return .timed_out;
    return .failed;
}

fn servicePump(conn: *Connection, pump: *StdinPump) bool {
    const chunk = pump.take() orelse return true;
    var frame = protocol.buildStdinChunkFrame(chunk.data, chunk.eof);
    defer frame.deinit();
    return conn.writeAll(frame.slice());
}

const PumpState = struct {
    refs: std.atomic.Value(u32),
    stopped: std.atomic.Value(bool),
    thread: ?HANDLE,
    wake_ev: HANDLE,
    done_ev: HANDLE,
    buf: []u8,
    req_len: usize,
    len: usize,
    eof: bool,
};

// Dedicated STD_INPUT_HANDLE reader. It never touches the pipe: the owning
// Connection writes each completed chunk. State is heap-allocated once, on the
// first real pull, so invocations that never read stdin pay zero syscalls.
pub const StdinPump = struct {
    state: ?*PumpState = null,
    pending: bool = false,

    pub fn pendingEvent(self: *StdinPump) ?HANDLE {
        if (!self.pending) return null;
        const st = self.state orelse return null;
        return st.done_ev;
    }

    pub fn request(self: *StdinPump, max_bytes: usize) bool {
        if (self.pending) return false;
        const st = self.state orelse blk: {
            const created = createState() orelse return false;
            self.state = created;
            break :blk created;
        };
        if (st.buf.len < max_bytes) st.buf = common.osRealloc(st.buf, max_bytes);
        st.req_len = max_bytes;
        self.pending = true;
        if (win.SetEvent(st.wake_ev) == 0) {
            self.pending = false;
            return false;
        }
        return true;
    }

    pub fn take(self: *StdinPump) ?struct { data: []const u8, eof: bool } {
        if (!self.pending) return null;
        const st = self.state orelse return null;
        self.pending = false;
        return .{ .data = st.buf[0..st.len], .eof = st.eof };
    }

    pub fn stop(self: *StdinPump) void {
        const st = self.state orelse return;
        self.state = null;
        self.pending = false;
        st.stopped.store(true, .release);
        _ = win.SetEvent(st.wake_ev);
        if (st.thread) |thread| {
            // Retry CancelSynchronousIo across a short budget so a worker that
            // passed stopped.load() just before the first call is still cancelled
            // once it enters ReadFile.
            var attempt: usize = 0;
            while (attempt < 5) : (attempt += 1) {
                _ = win.CancelSynchronousIo(thread);
                if (win.WaitForSingleObject(thread, 10) == win.WAIT_OBJECT_0) break;
            }
        }
        _ = releaseState(st);
    }
};

fn createState() ?*PumpState {
    const mem = common.osAlloc(@sizeOf(PumpState));
    const st: *PumpState = @ptrCast(@alignCast(mem.ptr));
    const wake_ev = win.createAutoEvent() orelse {
        common.osFree(mem);
        return null;
    };
    const done_ev = win.createAutoEvent() orelse {
        _ = win.CloseHandle(wake_ev);
        common.osFree(mem);
        return null;
    };
    st.* = .{
        .refs = std.atomic.Value(u32).init(2),
        .stopped = std.atomic.Value(bool).init(false),
        .thread = null,
        .wake_ev = wake_ev,
        .done_ev = done_ev,
        .buf = &.{},
        .req_len = 0,
        .len = 0,
        .eof = false,
    };
    // Start suspended so st.thread is published before pumpMain can run or call releaseState.
    const thread = win.CreateThread(null, 0, pumpMain, st, win.CREATE_SUSPENDED, null) orelse {
        _ = win.CloseHandle(wake_ev);
        _ = win.CloseHandle(done_ev);
        common.osFree(mem);
        return null;
    };
    st.thread = thread;
    _ = win.ResumeThread(thread);
    return st;
}

fn releaseState(st: *PumpState) bool {
    if (st.refs.fetchSub(1, .acq_rel) != 1) return false;
    if (st.thread) |thread| _ = win.CloseHandle(thread);
    _ = win.CloseHandle(st.wake_ev);
    _ = win.CloseHandle(st.done_ev);
    if (st.buf.len > 0) common.osFree(st.buf);
    const mem: [*]u8 = @ptrCast(st);
    common.osFree(mem[0..@sizeOf(PumpState)]);
    return true;
}

fn pumpMain(param: ?*anyopaque) callconv(.winapi) u32 {
    const st: *PumpState = @ptrCast(@alignCast(param orelse return 0));
    while (true) {
        if (win.WaitForSingleObject(st.wake_ev, win.INFINITE) != win.WAIT_OBJECT_0) break;
        if (st.stopped.load(.acquire)) break;
        const got = win.readStdinSome(st.buf[0..st.req_len]);
        if (st.stopped.load(.acquire)) break;
        st.len = got;
        st.eof = got == 0;
        _ = win.SetEvent(st.done_ev);
    }
    _ = releaseState(st);
    return 0;
}
