"""Loopback-only explicit FTPS for the optional Rust integration test."""
import datetime
from pathlib import Path
import secrets

from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import rsa
from cryptography.x509.oid import ExtendedKeyUsageOID, NameOID
from pyftpdlib.authorizers import DummyAuthorizer
from pyftpdlib.handlers import TLS_FTPHandler
from pyftpdlib.servers import FTPServer

root = Path.cwd()
if not root.name.startswith("sumafile-ftps-") or any(root.iterdir()):
    raise SystemExit("This fixture needs a new private test directory")

now = datetime.datetime.now(datetime.timezone.utc)


def common_name(name):
    return x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, name)])


def certificate(name, key, issuer, authority):
    return (x509.CertificateBuilder()
            .subject_name(common_name(name))
            .issuer_name(issuer)
            .public_key(key.public_key())
            .serial_number(x509.random_serial_number())
            .not_valid_before(now - datetime.timedelta(minutes=10))
            .not_valid_after(now + datetime.timedelta(hours=1))
            .add_extension(x509.BasicConstraints(ca=authority, path_length=None), critical=True)
            .add_extension(x509.SubjectKeyIdentifier.from_public_key(key.public_key()), critical=False))


# Only the test client reads this public root. Never install a certificate.
ca_key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
ca_name = "SumaFile test " + secrets.token_hex(8)
ca = certificate(ca_name, ca_key, common_name(ca_name), True).sign(ca_key, hashes.SHA256())
(root / "public.der").write_bytes(ca.public_bytes(serialization.Encoding.DER))
key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
leaf = (certificate("localhost", key, ca.subject, False)
        .add_extension(x509.AuthorityKeyIdentifier.from_issuer_public_key(ca_key.public_key()), critical=False)
        .add_extension(x509.SubjectAlternativeName([x509.DNSName("localhost")]), critical=False)
        .add_extension(x509.ExtendedKeyUsage([ExtendedKeyUsageOID.SERVER_AUTH]), critical=False)
        .sign(ca_key, hashes.SHA256()))
(root / "server.pem").write_bytes(
    leaf.public_bytes(serialization.Encoding.PEM) +
    key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                      serialization.NoEncryption()))

folder = root / "files"
folder.mkdir()
token = secrets.token_urlsafe(24)
users = DummyAuthorizer()
users.add_user("fixture", token, str(folder), perm="elradfmwMT")


class LocalServer(TLS_FTPHandler):
    tls_control_required = True
    tls_data_required = True
    certfile = str(root / "server.pem")
    authorizer = users

    def on_file_received(self, file):
        if Path(file).name.startswith(".sumafile-partial."):
            (folder / "arrived.bin").write_bytes(b"from another client")

    def ftp_MLST(self, path):
        # A permissions response can be indistinguishable from "missing".
        # The folder listing still exposes the newly arrived file.
        if Path(path).name == "arrived.bin":
            self.respond("550 Unavailable.")
            return
        return super().ftp_MLST(path)

    def on_login(self, username):
        with (root / "sessions").open("a", encoding="ascii") as log:
            log.write("login\n")


server = FTPServer(("127.0.0.1", 0), LocalServer)
(root / "starting").write_text(f"{server.socket.getsockname()[1]}\n{token}", encoding="ascii")
(root / "starting").rename(root / "ready")
server.serve_forever()
