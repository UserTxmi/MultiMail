"""Minimal Xlib/XTest client, only for the isolated worker's private Xvfb."""
import ctypes as C
import secrets
import struct

DISPLAY = ":71"
WIDTH, HEIGHT = 1920, 1046
I, U, L, UL, P = C.c_int, C.c_uint, C.c_long, C.c_ulong, C.c_void_p
ptr = C.POINTER


class Attributes(C.Structure):
    _fields_ = [(k, I) for k in ("x", "y", "width", "height", "border_width", "depth")] + [
        ("visual", P), ("root", UL), ("win_class", I), ("bit_gravity", I), ("win_gravity", I),
        ("backing_store", I), ("backing_planes", UL), ("backing_pixel", UL), ("save_under", I),
        ("colormap", UL), ("map_installed", I), ("map_state", I), ("all_event_masks", L),
        ("your_event_mask", L), ("do_not_propagate_mask", L), ("override_redirect", I), ("screen", P)]


class Message(C.Structure):
    _fields_ = [("type", I), ("serial", UL), ("send_event", I), ("display", P),
                ("window", UL), ("message_type", UL), ("format", I), ("data", L * 5)]


class Event(C.Union):
    _fields_ = [("client", Message), ("padding", L * 24)]


def auth_file(path):
    def field(b):
        return struct.pack("!H", len(b)) + b
    cookie = secrets.token_bytes(16)
    with path.open("xb") as stream:
        stream.write(struct.pack("!H", 65535) + field(b"") + field(b"71") +
                     field(b"MIT-MAGIC-COOKIE-1") + field(cookie))
    path.chmod(0o600)


def bind(lib, name, result, *args):
    fn = getattr(lib, name)
    fn.restype, fn.argtypes = result, list(args)
    return fn


class Display:
    def __init__(self):
        self.x = C.CDLL("libX11.so.6")
        self.xt = C.CDLL("libXtst.so.6")
        self.open = bind(self.x, "XOpenDisplay", P, C.c_char_p)
        self.close = bind(self.x, "XCloseDisplay", I, P)
        self.root_fn = bind(self.x, "XDefaultRootWindow", UL, P)
        self.query = bind(self.x, "XQueryTree", I, P, UL, ptr(UL), ptr(UL), ptr(ptr(UL)), ptr(U))
        self.geom = bind(self.x, "XGetGeometry", I, P, UL, ptr(UL), ptr(I), ptr(I), ptr(U), ptr(U), ptr(U), ptr(U))
        self.attrs = bind(self.x, "XGetWindowAttributes", I, P, UL, ptr(Attributes))
        self.atom = bind(self.x, "XInternAtom", UL, P, C.c_char_p, I)
        self.get = bind(self.x, "XGetWindowProperty", I, P, UL, UL, L, L, I, UL, ptr(UL), ptr(I),
                        ptr(UL), ptr(UL), ptr(P))
        self.free = bind(self.x, "XFree", I, P)
        self.move = bind(self.x, "XMoveResizeWindow", I, P, UL, I, I, U, U)
        self.focus = bind(self.x, "XSetInputFocus", I, P, UL, I, UL)
        self.sync = bind(self.x, "XSync", I, P, I)
        self.send = bind(self.x, "XSendEvent", I, P, UL, I, L, ptr(Event))
        self.motion = bind(self.xt, "XTestFakeMotionEvent", I, P, I, I, I, UL)
        self.button = bind(self.xt, "XTestFakeButtonEvent", I, P, U, I, UL)
        self.d = None

    def connect(self):
        self.d = self.open(DISPLAY.encode())  # never XOpenDisplay(NULL) / inherited display
        if self.d:
            self.root = self.root_fn(self.d)
            if self.geometry(self.root)[2:] != (WIDTH, HEIGHT):
                raise RuntimeError("incorrect virtual screen geometry")
        return bool(self.d)

    def finish(self):
        if self.d:
            self.close(self.d)
            self.d = None

    def geometry(self, win):
        root, x, y, w, h, border, depth = UL(), I(), I(), U(), U(), U(), U()
        if not self.geom(self.d, win, *map(C.byref, (root, x, y, w, h, border, depth))):
            raise RuntimeError("lost X window")
        return x.value, y.value, w.value, h.value

    def prop(self, win, name):
        actual, fmt, count, after, data = UL(), I(), UL(), UL(), P()
        key = self.atom(self.d, name, 1)
        if not key:
            return None
        status = self.get(self.d, win, key, 0, 128, 0, 0, *map(C.byref, (actual, fmt, count, after, data)))
        try:
            if status or not data.value or after.value or not count.value:
                return None
            if fmt.value == 8:
                return C.string_at(data, count.value)
            if fmt.value == 32:
                return list(C.cast(data, ptr(UL))[:count.value])
        finally:
            if data.value:
                self.free(data)
        return None

    def window(self, pid):
        root, parent, children, count = UL(), UL(), ptr(UL)(), U()
        if not self.query(self.d, self.root, *map(C.byref, (root, parent, children, count))):
            raise RuntimeError("cannot enumerate private display")
        try:
            for win in children[:count.value] if count.value else ():
                name = self.prop(win, b"_NET_WM_NAME") or self.prop(win, b"WM_NAME")
                if name != b"Bundle Mail":
                    continue
                owner = self.prop(win, b"_NET_WM_PID")
                if owner and owner != [pid]:
                    continue
                attrs = Attributes()
                if not self.attrs(self.d, win, C.byref(attrs)) or attrs.map_state != 2:  # IsViewable
                    continue
                w, h = attrs.width, attrs.height
                # Same title as the tiny failed-profile window; never count that as startup.
                if w >= 900 and h >= 530:
                    return win
        finally:
            if children:
                self.free(children)
        return None

    def configure(self, win):
        self.move(self.d, win, 0, 0, WIDTH, HEIGHT)
        self.focus(self.d, win, 1, 0)
        self.sync(self.d, 0)
        if self.geometry(win) != (0, 0, WIDTH, HEIGHT):
            raise RuntimeError("main window size/position did not settle")

    def select(self, *, top):
        # The private 1920x1046 Inbox uses 96 DPI. Click the row directly: an
        # automatic list refresh can discard keyboard focus between reads.
        if not (self.motion(self.d, 0, 130, 150 if top else 245, 0)
                and self.button(self.d, 1, 1, 0)
                and self.button(self.d, 1, 0, 0)):
            raise RuntimeError("private XTest input unavailable")
        self.sync(self.d, 0)

    def request_close(self, win):
        delete = self.atom(self.d, b"WM_DELETE_WINDOW", 1)
        if not delete or delete not in (self.prop(win, b"WM_PROTOCOLS") or []):
            raise RuntimeError("window has no close protocol")
        e = Event()
        e.client.type, e.client.display, e.client.window = 33, self.d, win  # ClientMessage
        e.client.message_type = self.atom(self.d, b"WM_PROTOCOLS", 1)
        e.client.format, e.client.data[0] = 32, delete
        if not self.send(self.d, win, 0, 0, C.byref(e)):
            raise RuntimeError("graceful close failed")
        self.sync(self.d, 0)
