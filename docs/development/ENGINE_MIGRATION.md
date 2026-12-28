# Hand off one queued copy to the isolated engine

For the desktop's explicit **Saved transfers…** copy and move handoff, see
[Background transfers](BACKGROUND_TRANSFERS.md#scope-and-recovery).
The developer command below applies only to a disposable fixture.

Use this developer command with an offline, disposable fixture on a fixed
NTFS drive. Keep the installed app and normal user profiles out of the
fixture. Nothing runs at application startup. The handoff prepares a
proposal. It does not start a service, copy bytes or grant permission to
overwrite a destination.

## Prepare the fixture

Build the [isolated engine and client](ENGINE_PILOT.md). The
`LegacyQueued` tests in `LocalCopyLegacyMigrationTests.cs` create real
legacy tickets with `TransferQueueStore.Reserve` and exercise the complete
handoff, including service adoption. For a manual run, start with a fixture
from that same queue writer and release its ticket lease. Use three sibling
folders under the fixture root.

| Folder | Required contents |
| --- | --- |
| `input` | An ordinary unaliased source file without alternate streams |
| `output` | A vacant destination with the same name as the input |
| `profile\transfer-queue` | One legacy `<guid>.queue` file without any other leases, entries or journals |

The profile must have no unrelated files. The command reads the legacy
header and item checksums, confirms the selected paths and verifies the
saved destination folder identity for version 2. Only unstarted, queued
single-file copies with no policy override qualify. Versions 1 and 2 must
use the checksum-backed rollback-journal format. Version 3 is a Sync
review and stays in the original queue. Moves, renamed outputs, running,
paused, held, interrupted and review jobs also stay in that queue.

## Run the handoff

Replace the sample root, stage, operation ID and file name with the
reviewed values. Use the original 32 lowercase hexadecimal digits from
the ticket name.

```powershell
$stage = 'R:\path\to\stage-...'
$profile = 'R:\path\to\fixture\profile'
$id = '25ee93df1dc142cf96336cfbd052570a'
& "$stage\SumaFile.PilotClient.exe" --migrate-queued $profile $id 'example.bin'
```

After a successful handoff, the same queue path contains an unaccepted
version 4 proposal. The original database is retained byte for byte at
`profile\legacy-<guid>.saved`. The copy owner marker prevents legacy
clients from resuming or forgetting the job. The next step in the test
harness uses the [single-ticket upgrade](ENGINE_PILOT.md#ownership-and-recovery)
with `SUMAFILE_COPY_MIGRATE_FROM` set to that GUID. The shared service
reports the proposal at watermark zero. Review the current source and
destination before any separate, explicit submission.

## Interrupted handoff

The command takes the original ticket lease and publishes an owner marker
before moving the legacy database. The unfinished marker binds the original
database hash, operation, paths, source revision and destination folder.
After publishing and checking the proposal, the command shortens the
marker to the single-ticket GUID. If interrupted, retry the **same command**
before starting the service. The tests stop the process after fencing,
archiving, proposal publication and final binding.

If evidence changed or the published proposal disappeared, leave the
entire workspace intact for review. Preserve the owner marker and any
saved database or staging remnants. Never rename the saved file back over
the proposal or clear the marker to force a retry. A partial temporary
file outside the queue cannot authorize work. This tool has no automatic
downgrade or bulk migration path.
