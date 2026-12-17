# Inspecting and calibrating transfer routes

Automatic transfers use passive storage and connection hints. The optional Windows developer tool can print the resource keys for a route and run a small, explicit experiment in disposable folders. It never edits transfer settings.

## Inspect a route

From the repository root in PowerShell, substitute the paths of interest. This command reads metadata and cached network state. It does not create test files or connect to a file server to measure its speed.

```powershell
cargo run --locked -p simplefile-service --example transfer_calibration -- inspect 'D:\Incoming' 'E:\Archive'
```

Results follow the input order. Each `id` identifies a volume or share for scheduling. `resources` also lists known shared disks, server and interface keys. Two partitions can use the same disk budget. A mapped letter and the corresponding UNC share use the same share key when the mapping resolves. A server can use more than one interface.

`confirmed` means a local volume GUID or a server and share name were identified. It says nothing about reachability, file ownership, or the server's backing media. `smb_observed` indicates an established TCP connection to port 445 at a matching address. A missing DNS cache entry, a tunnel, or a non-TCP transport can hide the connection. `metered` is `null` if cost is unknown. A virtual disk is marked as RAM-backed only when the driver explicitly identifies it that way.

## Run an isolated experiment

Use two different **existing, empty, disposable directories** on the route under test. Use a test share for network storage. Keep production data, live recovery folders, cloud mounts and application data outside both directories. A provider may retain deleted test files in its own recycle bin or snapshots. Check the test share's retention policy first.

```powershell
cargo run --locked --release -p simplefile-service --example transfer_calibration -- calibrate 'D:\TransferLab\Source' 'E:\TransferLab\Destination'
```

Both directories receive generated files. The tool rejects relative paths, roots, reparse points, populated directories, identical directory IDs, unidentified volumes, recognized cloud paths and known metered connections. It requires at least 64 MiB of free space per volume and 64 MiB of available system commit. A busy route or a pending review blocks the run. The normal local coordination and review directories may retain empty lock files.

Every fixture uses exclusive creation and deletion on handle close. The tool never recursively cleans a directory or deletes by pathname. Press **Ctrl+C** to stop. Windows closes the process handles on exit. If a provider fails to remove a generated file, inspect the disposable folder manually before another run. Generated names begin with `.sumafile-calibration-`.

## Reading the result

Each workload uses three timed passes per concurrency level. The small workload contains 32 files of 8 KiB. The large workload contains four files of 4 MiB. Each pass streams, flushes and reads back each copy. The BLAKE3 digest of both the source stream and destination must match the generated data. The full sweep writes at most 162.5 MiB of generated data across both directories before filesystem overhead, recycle storage or snapshots.

The experiment begins with one file at a time and tries two and four only within its safety and policy limits. Rotating, optical and unidentified media stay at one. Constrained routes and copies within one server stop at two. Existing route limits can lower these ceilings. A higher setting must improve median throughput by at least 8% without excessive 95th-percentile file latency. A failed check, a change in the observed route, or the two-minute cooperative time budget suppresses the recommendation. An operating system call already in progress may take longer to return.

Timings go to standard error. On success, standard output contains a JSON suggestion using the lower of the two workload recommendations. The sample includes warm caches and checksum work. It cannot establish sustained device speed, server-side copy behavior or recovery correctness. Use the [paired transfer measurements](../TRANSFER_TUNING.md#paired-windows-and-synology-measurements) for deeper comparisons.

## Reviewing a cap

Review and merge selected entries into `transfer-routes.json` in the local SumaFile data directory, normally `%LOCALAPPDATA%\SumaFile`. Keep a copy of existing limits. Never redirect the experiment straight into the settings file. The key in this example is illustrative. Use the exact key returned by `inspect` or `calibrate`.

```json
{
  "version": 1,
  "limits": {
    "volume:replace-with-the-observed-key": {
      "files": 2,
      "scanners": 1,
      "jobs": 1,
      "bandwidth_mib": 10
    }
  }
}
```

All four limits are optional positive integers. `files` and `scanners` allow 1–32, `jobs` allows 1–2, and `bandwidth_mib` allows 1–1,048,576 MiB/s. `*` applies to every resource. The lowest matching cap wins. The calibration suggestion uses the destination volume key, so it also affects other jobs that use that volume. It proposes one job and one scanner, and leaves bandwidth unchanged. Disk numbers and interface IDs can change across device or connection changes. Recheck those keys before reusing a profile. Remove a limit to restore automatic behavior.
