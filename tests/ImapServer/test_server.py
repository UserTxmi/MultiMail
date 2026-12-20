"""End-to-end tests against the fixture CLI, using only Python's standard library.

By default, the system OpenSSL command generates a disposable loopback certificate.
Alternatively: python3 test_server.py --cert TEST_CERT.pem --key TEST_KEY.pem
The supplied certificate must be trusted by itself and valid for 127.0.0.1.
"""

import argparse
from email import policy
from email.parser import BytesParser
import imaplib
from pathlib import Path
import re
import selectors
import ssl
import subprocess
import sys
import tempfile
import unittest


class FixtureTest(unittest.TestCase):
    pair = None

    @classmethod
    def setUpClass(cls):
        if cls.pair:
            cert, key = cls.pair
        else:
            temp = tempfile.TemporaryDirectory()
            cls.addClassCleanup(temp.cleanup)
            cert, key = (Path(temp.name) / name for name in ("test.crt", "test.key"))
            subprocess.run([
                "openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                "-subj", "/CN=MultiMail loopback test", "-addext", "subjectAltName=IP:127.0.0.1",
                "-addext", "basicConstraints=critical,CA:TRUE",
                "-addext", "keyUsage=critical,digitalSignature,keyEncipherment,keyCertSign",
                "-addext", "extendedKeyUsage=serverAuth", "-out", cert, "-keyout", key,
            ], check=True, capture_output=True, timeout=30)

        cls.trust = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        cls.trust.load_verify_locations(cafile=cert)
        server = Path(__file__).with_name("server.py")
        proc = subprocess.Popen([sys.executable, "-I", "-B", server, "--cert", cert, "--key", key],
                                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE)

        def stop():
            proc.terminate()
            try:
                proc.communicate(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.communicate()

        cls.addClassCleanup(stop)
        with selectors.DefaultSelector() as selector:
            selector.register(proc.stdout, selectors.EVENT_READ)
            if not selector.select(timeout=5):
                raise RuntimeError("fixture did not announce its port")
            first = proc.stdout.readline(80)
        if not re.fullmatch(rb"[1-9][0-9]{0,4}\n", first) or int(first) > 65535:
            raise RuntimeError("first stdout line was not an ephemeral port")
        cls.port = int(first)

    def connection(self):
        client = imaplib.IMAP4_SSL("127.0.0.1", self.port, ssl_context=self.trust, timeout=5)
        self.addCleanup(lambda: client.shutdown() if client.sock.fileno() >= 0 else None)
        return client

    def inbox(self):
        client = self.connection()
        self.assertEqual(client.login("reader@example.org", "demo-pass")[0], "OK")
        self.assertEqual(client.select("INBOX", readonly=True), ("OK", [b"2"]))
        return client

    def test_login_capability_and_logout(self):
        client = self.connection()
        self.assertIn("IMAP4REV1", client.capabilities)
        self.assertFalse(any(x.startswith("AUTH=") for x in client.capabilities))
        with self.assertRaises(imaplib.IMAP4.error):
            client.login("reader@example.org", "wrong-demo-password")
        with self.assertRaises(imaplib.IMAP4.error):
            client.login("other@example.org", "demo-pass")
        self.assertEqual(client.login("reader@example.org", "demo-pass")[0], "OK")
        self.assertEqual(client.logout()[0], "BYE")
        self.assertEqual(client.sock.fileno(), -1)

    def test_discovery_and_summary(self):
        client = self.connection()
        client.login("reader@example.org", "demo-pass")
        self.assertEqual(client.list('""', '""'), ("OK", [b'(\\Noselect) "/" ""']))
        inbox = b'(\\HasNoChildren) "/" "INBOX"'
        self.assertEqual(client.list('""', "INBOX"), ("OK", [inbox]))
        for pattern in ("*", "%"):
            self.assertEqual(client.list('""', pattern), ("OK", [inbox,
                b'(\\HasNoChildren \\Archive) "/" "Archive"', b'(\\Noselect) "/" "Groups"']))
        self.assertEqual(client.select("INBOX", readonly=True), ("OK", [b"2"]))
        self.assertEqual(client.response("UIDVALIDITY")[1], [b"42"])
        self.assertEqual(client.response("UIDNEXT")[1], [b"8"])
        kind, summaries = client.fetch("1:*", "(UID FLAGS ENVELOPE INTERNALDATE RFC822.SIZE BODYSTRUCTURE)")
        self.assertEqual(kind, "OK")
        self.assertEqual(len(summaries), 2)
        self.assertIn(b"1 (UID 1 FLAGS (\\Seen)", summaries[0])
        self.assertIn(b"2 (UID 7 FLAGS ()", summaries[1])
        self.assertIn(b'"MultiMail test"', summaries[1])
        self.assertIn(b'(("Fixture Sender" NIL "sender" "example.org"))', summaries[1])
        self.assertIn(b'INTERNALDATE "01-Jan-2026 12:00:00 +0000"', summaries[1])
        self.assertIn(b'BODYSTRUCTURE ("TEXT" "PLAIN" ("CHARSET" "UTF-8") NIL NIL "7BIT" 16 1)',
                      summaries[1])
        size = int(re.search(rb"RFC822\.SIZE ([0-9]+)", summaries[1])[1])
        kind, parts = client.uid("FETCH", "7", "(BODY.PEEK[])")
        self.assertEqual(kind, "OK")
        message = parts[0][1]
        self.assertEqual(len(message), size)
        parsed = BytesParser(policy=policy.default).parsebytes(message)
        self.assertEqual(parsed["Subject"], "MultiMail test")
        self.assertEqual(parsed.get_body().get_payload(decode=True), b"MultiMail test\r\n")

    def test_folder_specific_uid(self):
        client = self.inbox()
        self.assertEqual(client.select("Archive", readonly=True), ("OK", [b"54"]))
        self.assertEqual(client.response("UIDVALIDITY")[1], [b"42"])
        self.assertEqual(client.uid("FETCH", "7", "(BODY.PEEK[TEXT])")[1][0][1], b"Archived message 7.\r\n")
        self.assertEqual(client.select("archive", readonly=True)[0], "NO")
        self.assertEqual(client.select("Groups", readonly=True)[0], "NO")

    def test_uid_peek_sections_and_flags(self):
        client = self.inbox()
        expected_flags = ("OK", [b"2 (UID 7 FLAGS ())"])
        self.assertEqual(client.uid("FETCH", "7", "(FLAGS)"), expected_flags)
        kind, data = client.uid("FETCH", "7", "(BODY.PEEK[1.MIME] BODY.PEEK[1] BODY.PEEK[TEXT])")
        self.assertEqual(kind, "OK")
        literals = []
        for entry in data:
            if isinstance(entry, tuple):
                label, content = entry
                field = re.search(rb"BODY\[([^]]*)\] \{([0-9]+)\}$", label)
                self.assertIsNotNone(field)
                self.assertEqual(int(field[2]), len(content))
                literals.append((field[1], content))
        self.assertEqual([name for name, _ in literals], [b"1.MIME", b"1", b"TEXT"])
        self.assertEqual(literals[1][1], b"MultiMail test\r\n")
        self.assertEqual(literals[2][1], literals[1][1])
        mime_part = BytesParser(policy=policy.default).parsebytes(literals[0][1] + literals[1][1])
        self.assertEqual(mime_part.get_content_type(), "text/plain")
        self.assertEqual(mime_part.get_content_charset(), "utf-8")
        self.assertEqual(mime_part.get_content().strip(), "MultiMail test")
        self.assertEqual(client.uid("FETCH", "7", "(FLAGS)"), expected_flags)
        self.assertEqual(client.uid("FETCH", "2", "(UID)"), ("OK", [None]))
        self.assertEqual(client.fetch("2", "(UID)"), ("OK", [b"2 (UID 7)"]))

    def test_writes_refused_without_changing_mailbox(self):
        client = self.inbox()
        self.assertEqual(client.store("2", "+FLAGS", "(\\Seen)")[0], "NO")
        self.assertEqual(client.uid("STORE", "7", "+FLAGS", "(\\Deleted)")[0], "NO")
        self.assertEqual(client.expunge()[0], "NO")
        self.assertEqual(client.create("NewMailbox")[0], "NO")
        self.assertEqual(client.copy("1", "INBOX")[0], "NO")
        self.assertEqual(client.uid("FETCH", "7", "(FLAGS)"), ("OK", [b"2 (UID 7 FLAGS ())"]))
        self.assertEqual(client.close()[0], "OK")
        self.assertEqual(client.select("INBOX", readonly=True), ("OK", [b"2"]))
        self.assertEqual(client.logout()[0], "BYE")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(add_help=False, allow_abbrev=False)
    cli.add_argument("--cert")
    cli.add_argument("--key")
    options, remaining = cli.parse_known_args()
    if bool(options.cert) != bool(options.key):
        cli.error("--cert and --key must be supplied together")
    if options.cert:
        FixtureTest.pair = (options.cert, options.key)
    unittest.main(argv=[sys.argv[0], *remaining])
