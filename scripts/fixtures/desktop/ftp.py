"""Optional plain FTP fixture for the pane tests. Requires pyftpdlib."""
import json
from pathlib import Path
import sqlite3

from pyftpdlib.authorizers import DummyAuthorizer
from pyftpdlib.handlers import FTPHandler
from pyftpdlib.servers import FTPServer

base = Path.cwd().resolve()
if base.name != "ftp" or not (base / ".sumafile-ui-smoke").is_file():
    raise SystemExit("Expected a private FTP test folder")
info = json.loads((base / "info.json").read_text(encoding="utf8"))
authorizer = DummyAuthorizer()
authorizer.add_user(info["user"], info["password"], str(base / "server"), perm="elradfmwMT")
class CountingHandler(FTPHandler):
    """Count only file reads and metadata commands, without paths or login data."""

    def pre_process_command(self, line, cmd, arg):
        if cmd in ("MLST", "MLSD", "RETR", "LIST"):
            with (base / "ftp-commands.txt").open("a", encoding="ascii") as stream:
                stream.write(cmd + "\n")
        return super().pre_process_command(line, cmd, arg)


CountingHandler.authorizer = authorizer
server = FTPServer(("127.0.0.1", 0), CountingHandler)
with sqlite3.connect(base / "state" / "metadata.db") as db:
    row = db.execute(
        """UPDATE remote_profiles SET protocol='ftp', name='Studio FTP',
           insecure_plain_ftp=1, trusted_host_fingerprint=null, credential_target=null,
           port=? WHERE host='127.0.0.1'""",
        (server.socket.getsockname()[1],),
    )
    if row.rowcount != 1:
        raise SystemExit("Expected a single loopback profile")
(base / "ftp-ready").touch(exist_ok=False)
server.serve_forever()
