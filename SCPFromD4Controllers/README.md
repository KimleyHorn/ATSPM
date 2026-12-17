# D4 controller downloads

This .NET 8 application downloads controller logs using SFTP or FTP, selected from
the latest non-deleted, enabled signals matching `RegionalControllerType`.
Set that ID for the target database; controller type IDs vary by deployment.
Optional per-signal SFTP ports and physical-location fallbacks remain supported.

## Transfer completion

Both protocols write to a unique same-directory `.download` file that the decoder
ignores. Before publication the downloader requires a known remote byte count,
checks the received length, flushes and closes the local stream, and rechecks remote
size and modification time (when available). It then atomically renames to the final
filename without overwrite. Only after publication is remote deletion attempted.
Interrupted, short, unsuccessful or changed-source transfers leave no final file
and do not delete the remote source. Temporary-file cleanup is best-effort; a crash
or cleanup error can leave excluded `.download` files for manual inspection.

FTP must support reporting a file size; an unknown size fails closed. Transfers are
binary. These checks verify transport completeness against remote metadata, not a
checksum or the validity of an already-corrupt remote gzip. Existing final files
from older releases are not automatically trusted or repaired: inspect them before
clearing quarantine or allowing decoding. Prefer closed controller logs and enable
`SkipCurrentLog` for SFTP where appropriate.

## Endpoint isolation and listing

Locks, run-level listing-timeout suppression, and persistent quarantine markers use
protocol + normalized host + effective port. Controllers behind one IP on different
forwarded SFTP ports are independent. FTP uses port 21; SFTP defaults to 22 unless a
signal port is configured. Different signals using the same endpoint are serialized.

Recursive FTP listing visits each normalized directory once and deduplicates
normalized, case-sensitive remote paths before any transfers. Distinct remote files
whose basenames collide on the local Windows filesystem fail preflight without
downloading, deleting or quarantining a controller. Resolve the directory/name
mapping before retrying such a controller.

## Quarantine and settings

- Downloads require `DeleteFilesAfterFTP=true`.
- Existing final filenames or failed remote deletion quarantine that endpoint.
  Inspect both local and remote copies before clearing the marker under
  `LocalDirectory/.controller-quarantine`.
- New markers identify an endpoint; older IP-only marker files remain untouched
  and are no longer applied to every port on that host. Existing-file checks still
  apply and will quarantine the correct endpoint when needed.
- `FTPListingTimeoutInSeconds` defaults to 180. The endpoint is skipped for the rest
  of the run on timeout; cancellation propagates through listing and cleanup is
  deferred so an unresponsive FTP client does not hold up the worker's return.

Merge `AppSettings.example.config` into the site's existing appSettings section;
it is not a full replacement config and contains no credentials.

## Build and deployment

Build `SCPFromD4Controllers.csproj` in Release with a .NET 8-compatible SDK and the
.NET Framework prerequisites used by `MOE.Common`. SDK transitive project-reference
inference is disabled for the legacy dependency graph; referenced projects still build.

Deploy a complete framework-dependent publish output with .NET 8 installed for the
matching architecture, or a complete self-contained distribution. Do not mix output
from the two modes. Preserve site configuration, connection strings and keys.
Never run the downloader just to smoke-test a build: it can update connection types,
download logs and delete remote files. Live controller behavior must be verified
in the deployment environment before unattended rollout.
