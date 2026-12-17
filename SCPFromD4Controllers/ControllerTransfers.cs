using Serilog;

namespace SCPFromD4Controllers;

internal static class ControllerTransfers
{
    internal static string EndpointKey(string host, string protocol, int port)
    {
        if (string.IsNullOrWhiteSpace(host) || port < 1 || port > 65535)
            throw new ArgumentException("A controller requires a host and a valid port.");
        return protocol.Trim().ToLowerInvariant() + "|" + host.Trim().ToLowerInvariant() + "|" + port;
    }

    internal static string NormalizeRemotePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("Empty remote path.");
        var absolute = path.StartsWith('/');
        var parts = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == ".." && parts.Count > 0 && parts[^1] != "..") parts.RemoveAt(parts.Count - 1);
            else if (part == ".." && absolute) continue;
            else parts.Add(part);
        }
        return (absolute ? "/" : "") + string.Join("/", parts);
    }

    internal static List<(string RemotePath, string FileName)> BuildDownloadPlan(
        IEnumerable<(string RemotePath, string FileName)> listing)
    {
        var remotePaths = new HashSet<string>(StringComparer.Ordinal);
        var destinations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string RemotePath, string FileName)>();
        foreach (var item in listing)
        {
            var remote = NormalizeRemotePath(item.RemotePath);
            if (!remotePaths.Add(remote)) continue;
            var name = item.FileName;
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
                name != name.TrimEnd(' ', '.') ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name != Path.GetFileName(name))
                throw new InvalidDataException("Unsafe remote filename: " + name);
            if (destinations.TryGetValue(name, out var existing))
                throw new InvalidDataException($"Distinct remote files {existing} and {remote} map to {name}; no downloads started.");
            destinations.Add(name, remote);
            result.Add((remote, name));
        }
        return result;
    }

    internal static async Task DownloadAndPublishAsync(string destination, long expectedSize,
        Func<Stream, Task> download, Func<Task> verifyRemote)
    {
        // A missing SIZE response is not proof of a complete transfer. Leave the remote intact.
        if (expectedSize < 0) throw new InvalidDataException("Cannot verify remote file size: " + destination);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!,
            "." + Path.GetFileName(destination) + "." + Guid.NewGuid().ToString("N") + ".download");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, FileOptions.SequentialScan))
            {
                await download(stream);
                if (stream.Length != expectedSize)
                    throw new InvalidDataException($"Incomplete transfer for {destination}: {stream.Length}/{expectedSize} bytes.");
                stream.Flush(flushToDisk: true);
            }
            await verifyRemote();
            // Same-directory rename publishes only the complete, closed file and never overwrites.
            File.Move(temporary, destination);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException ex) { Log.Warning(ex, "Unpublished download retained path={Path}", temporary); }
            catch (UnauthorizedAccessException ex) { Log.Warning(ex, "Unpublished download retained path={Path}", temporary); }
        }
    }
}
