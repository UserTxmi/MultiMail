"""Run the client against an isolated IMAP fixture; trust its certificate only in the test process."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile

HERE = Path(__file__).resolve().parent
CLIENT = ([str(Path(sys.argv[1]).resolve())] if len(sys.argv) == 2 else
          ['dotnet', str(HERE / 'bin/Release/net10.0/MultiMail.ConnectionTests.dll')])
SERVER = HERE.parent / 'ImapServer/server.py'


def imap(server):
    with tempfile.TemporaryDirectory() as directory:
        cert = Path(directory) / 'test.crt'
        key = Path(directory) / 'test.key'
        subprocess.run(['openssl', 'req', '-newkey', 'rsa:2048', '-nodes', '-x509', '-days', '1',
                        '-subj', '/CN=MultiMail test', '-addext', 'subjectAltName=IP:127.0.0.1',
                        '-addext', 'basicConstraints=critical,CA:TRUE', '-out', cert, '-keyout', key],
                       check=True, capture_output=True, timeout=25)
        with subprocess.Popen([sys.executable, '-I', '-B', server, '--cert', cert, '--key', key],
                              stdout=subprocess.PIPE, text=True) as process:
            try:
                port = str(int(process.stdout.readline()))
                subprocess.run([*CLIENT, '--imap', port, 'untrusted'], timeout=35, check=True)
                isolated_vault(port, cert)
            finally:
                process.terminate()


def isolated_vault(port, cert):
    with tempfile.TemporaryDirectory() as home:
        env = dict(HOME=home, XDG_RUNTIME_DIR=home, XDG_DATA_HOME=home + '/data',
                   PATH=os.environ['PATH'], LANG='C.UTF-8', MM_ISOLATED_KEYRING='yes', SSL_CERT_FILE=str(cert))
        subprocess.run(['dbus-run-session', '--', sys.executable, '-I', '-B', '-c', '''
import subprocess,sys
subprocess.run(['gnome-keyring-daemon','--unlock','--components=secrets'],
               input=b'isolated-test',check=True,capture_output=True,timeout=8)
subprocess.run(sys.argv[1:],check=True,timeout=45)
''', *CLIENT, '--isolated-vault', port], env=env, check=True, timeout=60)


if __name__ == '__main__':
    subprocess.run(CLIENT, check=True, timeout=15)
    imap(SERVER)
