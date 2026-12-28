namespace FlexyParse.Hosting;

public sealed class ProcessingMonitor(TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly DateTimeOffset _startedAt = clock.GetUtcNow();
    private readonly Dictionary<string, Document> _documents = [];
    private readonly HashSet<string> _sources = [];
    private long _processed;
    private long _failed;

    internal sealed record Document(string FileName, string Status, DateTimeOffset Since);
    internal sealed record Snapshot(DateTimeOffset StartedAt, long ProcessedDocuments, long FailedDocuments,
        int PendingSources, Document[] Documents);

    internal void Register(ConversionBatch batch)
    {
        lock (_gate)
        {
            if (batch.SourceRequestPath is not null)
            {
                _sources.Add(batch.Directory);
                return;
            }

            _sources.Remove(batch.Directory);
            var now = clock.GetUtcNow();
            foreach (var file in batch.Files)
            {
                // Staged paths are unique even when several archive entries share a name.
                _documents[file.Path] = new(file.FileName, "queued", now);
            }
        }
    }

    internal void Start(string path)
    {
        lock (_gate)
        {
            _documents[path] = _documents[path] with { Status = "processing", Since = clock.GetUtcNow() };
        }
    }

    internal void Complete(string path, bool succeeded)
    {
        lock (_gate)
        {
            _documents.Remove(path);
            if (succeeded) _processed++;
            else _failed++;
        }
    }

    internal void Remove(ConversionBatch batch)
    {
        lock (_gate)
        {
            _sources.Remove(batch.Directory);
            foreach (var file in batch.Files) _documents.Remove(file.Path);
        }
    }

    internal Snapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new(_startedAt, _processed, _failed, _sources.Count, [.. _documents.Values]);
        }
    }
}
