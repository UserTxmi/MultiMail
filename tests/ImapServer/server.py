"""A read-only, loopback IMAP4rev1 fixture. All mailbox data is fictitious."""

import argparse
from dataclasses import dataclass
import re
import shlex
import socketserver
import ssl


HOST = "127.0.0.1"
UIDVALIDITY = 42
DATE = b"Thu, 1 Jan 2026 12:00:00 +0000"
MIME = b"Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: 7bit\r\n\r\n"
HTML = b'<p>Safe &amp; sound</p><script>invisible</script><img src="https://fixture.invalid/track">'
FILE = b"AAEC/w==\r\n"
FROM = b'(("Fixture Sender" NIL "sender" "example.org"))'
TO = b'((NIL NIL "reader" "example.org"))'


@dataclass(frozen=True)
class Message:
    uid: int
    subject: bytes
    body: bytes
    flags: bytes

    @property
    def message_id(self):
        return b"<fixture-%d@example.org>" % self.uid

    @property
    def header(self):
        return (b"Date: " + DATE + b"\r\nFrom: Fixture Sender <sender@example.org>\r\n"
                b"To: reader@example.org\r\nSubject: " + self.subject + b"\r\nMessage-ID: "
                + self.message_id + b"\r\nMIME-Version: 1.0\r\n" + MIME)

    @property
    def envelope(self):
        return b'("%s" "%s" %s %s %s %s NIL NIL NIL "%s")' % (
            DATE, self.subject, FROM, FROM, FROM, TO, self.message_id)

    @property
    def structure(self):
        if self.uid == 107:
            return (b'(("TEXT" "HTML" ("CHARSET" "UTF-8") NIL NIL "7BIT" %d 1)'
                    b'("APPLICATION" "OCTET-STREAM" NIL NIL NIL "BASE64" %d NIL '
                    b'("ATTACHMENT" ("FILENAME" "../sample.bin"))) "MIXED")' % (len(HTML), len(FILE)))
        return b'("TEXT" "PLAIN" ("CHARSET" "UTF-8") NIL NIL "7BIT" %d %d)' % (
            len(self.body), self.body.count(b"\r\n"))


MAILBOX = (
    Message(1, b"Fixture welcome", b"Welcome to the MultiMail test inbox.\r\n", b"(\\Seen)"),
    Message(7, b"MultiMail test", b"MultiMail test\r\n", b"()"),
)
# Deliberately reuse both UID and UIDVALIDITY across different folders.
ARCHIVE = tuple(Message(uid, b"Archive %d" % uid, b"Archived message %d.\r\n" % uid, b"()")
                for uid in range(1, 108, 2))
WRITES = {b"APPEND", b"STORE", b"COPY", b"MOVE", b"EXPUNGE", b"CREATE", b"DELETE",
          b"RENAME", b"SUBSCRIBE", b"UNSUBSCRIBE"}
NUMBER = rb"(?:[1-9][0-9]{0,9}|\*)"
RANGE = NUMBER + rb"(?::" + NUMBER + rb")?"
SEQUENCE_SET = re.compile(RANGE + rb"(?:," + RANGE + rb")*")
SECTION = re.compile(rb"BODY\.PEEK\[(|TEXT|HEADER|[12]|[12]\.MIME)\](?:<([0-9]{1,10})\.([0-9]{1,10})>)?")
SUMMARY = {b"UID", b"FLAGS", b"ENVELOPE", b"INTERNALDATE", b"RFC822.SIZE", b"BODYSTRUCTURE", b"BODY"}


def arguments(raw):
    # This fixture only accepts atoms or quoted strings, never client literals.
    try:
        return shlex.split(raw.decode("ascii"), comments=False, posix=True)
    except (UnicodeDecodeError, ValueError):
        return []


def requested_ranges(raw, last):
    if not SEQUENCE_SET.fullmatch(raw):
        raise ValueError("invalid sequence set")

    def point(value):
        return last if value == b"*" else int(value)

    result = []
    for interval in raw.split(b","):
        a, _, b = interval.partition(b":")
        low, high = sorted((point(a), point(b or a)))
        result.append((low, high))
    return result


def fetch_items(raw, uid_mode):
    if raw.startswith(b"(") and raw.endswith(b")"):
        raw = raw[1:-1]
    items = raw.upper().split()
    if not items or any(x not in SUMMARY and not SECTION.fullmatch(x) for x in items):
        raise ValueError("unsupported fetch item")
    if uid_mode and b"UID" not in items:
        items.insert(0, b"UID")
    return items


def fetch_field(item, msg):
    if item == b"UID":
        return b"UID %d" % msg.uid
    if item == b"FLAGS":
        return b"FLAGS " + msg.flags
    if item == b"ENVELOPE":
        return b"ENVELOPE " + msg.envelope
    if item == b"INTERNALDATE":
        return b'INTERNALDATE "01-Jan-2026 12:00:00 +0000"'
    if item == b"RFC822.SIZE":
        return b"RFC822.SIZE %d" % (len(msg.header) + len(msg.body))
    if item in (b"BODYSTRUCTURE", b"BODY"):
        return item + b" " + msg.structure
    name, start, count = SECTION.fullmatch(item).groups()
    contents = {b"": msg.header + msg.body, b"HEADER": msg.header, b"TEXT": msg.body,
                b"1": HTML if msg.uid == 107 else msg.body,
                b"1.MIME": MIME.replace(b"plain", b"html") if msg.uid == 107 else MIME,
                b"2": FILE, b"2.MIME": b'Content-Type: application/octet-stream\r\nContent-Disposition: '
                b'attachment; filename="../sample.bin"\r\nContent-Transfer-Encoding: base64\r\n\r\n'}[name]
    label = b"BODY[" + name + b"]"
    if start is not None:
        offset = int(start)
        contents = contents[offset:offset + int(count)]
        label += b"<%d>" % offset
    return label + b" {%d}\r\n" % len(contents) + contents


def session(reader, writer):
    def send(line):
        writer.write(line + b"\r\n")
        writer.flush()

    send(b"* OK [CAPABILITY IMAP4rev1] MultiMail fixture ready")
    authenticated = selected = False
    mailbox = MAILBOX
    while True:
        line = reader.readline(8193)
        if not line or len(line) > 8192 or not line.endswith(b"\r\n"):
            return
        fields = line[:-2].split(b" ", 2)
        if len(fields) < 2 or not re.fullmatch(rb"[A-Za-z0-9._-]{1,64}", fields[0]):
            send(b"* BAD Invalid command")
            continue
        tag, command = fields[0], fields[1].upper()
        args = fields[2] if len(fields) > 2 else b""

        def done(status):
            send(tag + b" " + status)

        if command == b"LOGOUT":
            send(b"* BYE Closing connection")
            done(b"OK LOGOUT completed")
            return
        if command == b"CAPABILITY":
            send(b"* CAPABILITY IMAP4rev1")
            done(b"OK CAPABILITY completed")
            continue
        if command == b"NOOP":
            done(b"OK NOOP completed")
            continue
        if command == b"LOGIN" and not authenticated:
            if arguments(args) == ["reader@example.org", "demo-pass"]:
                authenticated = True
                done(b"OK [CAPABILITY IMAP4rev1] LOGIN completed")
            else:
                done(b"NO [AUTHENTICATIONFAILED] Invalid demo login")
            continue
        if not authenticated:
            done(b"NO Authenticate first")
            continue
        uid_mode = command == b"UID"
        if uid_mode:
            inner, _, args = args.partition(b" ")
            command = inner.upper()
        if command in WRITES:
            done(b"NO [NOPERM] Read-only fixture")
        elif uid_mode and command != b"FETCH":
            done(b"BAD Unsupported UID command")
        elif command in (b"LIST", b"LSUB"):
            values = arguments(args)
            if len(values) != 2:
                done(b"BAD Invalid mailbox pattern")
                continue
            reference, pattern = values
            if not reference and not pattern:
                send(b'* ' + command + b' (\\Noselect) "/" ""')
            elif not reference:
                if pattern.upper() in ("*", "%", "INBOX"):
                    send(b'* ' + command + b' (\\HasNoChildren) "/" "INBOX"')
                if pattern in ("*", "%", "Archive"):
                    send(b'* ' + command + b' (\\HasNoChildren \\Archive) "/" "Archive"')
                if pattern in ("*", "%", "Groups"):
                    send(b'* ' + command + b' (\\Noselect) "/" "Groups"')
            done(b"OK LIST completed")
        elif command in (b"EXAMINE", b"SELECT"):
            values = arguments(args)
            if len(values) != 1 or (values[0].upper() != "INBOX" and values[0] != "Archive"):
                selected = False
                done(b"NO No such mailbox")
                continue
            selected = True
            mailbox = ARCHIVE if values[0] == "Archive" else MAILBOX
            send(b"* FLAGS (\\Seen)")
            send(b"* OK [PERMANENTFLAGS ()] Read-only flags")
            send(b"* %d EXISTS" % len(mailbox))
            send(b"* 0 RECENT")
            send(b"* OK [UIDVALIDITY %d] Stable UID namespace" % UIDVALIDITY)
            send(b"* OK [UIDNEXT %d] Next UID" % (mailbox[-1].uid + 1))
            done(b"OK [READ-ONLY] Mailbox selected")
        elif command == b"FETCH" and selected:
            sequence, _, specs = args.partition(b" ")
            try:
                ranges = requested_ranges(sequence, mailbox[-1].uid if uid_mode else len(mailbox))
                items = fetch_items(specs, uid_mode)
            except ValueError:
                done(b"BAD Invalid FETCH")
                continue
            for index, msg in enumerate(mailbox, 1):
                number = msg.uid if uid_mode else index
                if any(low <= number <= high for low, high in ranges):
                    data = b" ".join(fetch_field(x, msg) for x in items)
                    send(b"* %d FETCH (" % index + data + b")")
            done(b"OK FETCH completed")
        elif command == b"CLOSE" and selected:
            selected = False
            done(b"OK CLOSE completed")
        else:
            done(b"BAD Unsupported command or state")


class Handler(socketserver.BaseRequestHandler):
    def handle(self):
        self.request.settimeout(15)
        try:
            with self.server.context.wrap_socket(self.request, server_side=True) as conn:
                with conn.makefile("rb") as reader, conn.makefile("wb") as writer:
                    session(reader, writer)
        except OSError:
            # A peer can disconnect before LOGOUT, including during the TLS handshake.
            return


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cert", required=True)
    parser.add_argument("--key", required=True)
    args = parser.parse_args()
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.load_cert_chain(args.cert, args.key)
    with socketserver.ThreadingTCPServer((HOST, 0), Handler) as server:
        server.daemon_threads = True
        server.context = context
        print(server.server_address[1], flush=True)
        server.serve_forever()


if __name__ == "__main__":
    main()
