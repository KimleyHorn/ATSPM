# D4 controller downloads

This .NET 8 application downloads controller logs using SFTP or FTP, selected from
the latest non-deleted, enabled signals matching `RegionalControllerType`.
Set the controller type to the ID in the target database; IDs vary by deployment.
The existing optional per-signal SFTP port and physical-location fallbacks remain supported.

## Transfer safeguards

- Downloads require `DeleteFilesAfterFTP=true`.
- Workers for signals sharing an IP are serialized to avoid competing controller transfers.
- Existing local filenames stop downloads and quarantine the controller instead of overwriting.
- SFTP uses create-new local files and skips the current log before downloading when configured.
- Failed remote deletion also quarantines the controller. Inspect the local/remote files before
  clearing the corresponding marker in `LocalDirectory/.controller-quarantine`.
- `FTPListingTimeoutInSeconds` defaults to 180. A timed-out controller is skipped for the rest
  of the run; cancellation propagates through recursive listing and cleanup is deferred so an
  unresponsive FTP client does not hold up the worker's return.

`AppSettings.example.config` contains only the new setting. Merge it into the site's
existing appSettings section; it is not a replacement for the full deployed config.
Site credentials and deployment configuration are intentionally not changed by this upgrade.

Quarantine does not verify file contents or prove an interrupted download is complete.
Pause decoding while investigating incomplete files. Remote-controller behavior must be
verified in the deployment environment before unattended rollout.

## Build and deployment

Build `SCPFromD4Controllers.csproj` in Release with a .NET 8-compatible SDK and the
.NET Framework build prerequisites used by `MOE.Common`. The project disables SDK
transitive project-reference inference for the legacy dependency graph; normal referenced
project builds still run.

Deploy a complete, consistent framework-dependent publish output with the x64 .NET 8
runtime installed, or publish a complete self-contained distribution. Avoid mixing output
from the two modes: leftover app-local host DLLs can redirect runtime discovery.
Preserve the site's configuration, connection strings, private keys and credentials.
Never start the downloader merely to smoke-test a build: it can update connection types,
download controller logs and delete remote files.
