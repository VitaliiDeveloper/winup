namespace Winup.Core;

public sealed record CleanedItem(string Id, string Label, Level Level, long FreedBytes, int Removed, int Failed, string? SkippedBecause, IReadOnlyList<string> Problems)
{
    /// <summary>Skipped, or nothing of it could be moved. Some files in use while the rest went is still a cleanup.</summary>
    public bool NotCleaned => SkippedBecause is not null || (Failed > 0 && Removed == 0);
}

/// <param name="Interrupted">Stopped by Ctrl+C: <see cref="Items"/> holds what was done before that.</param>
public sealed record CleanResult(DateTime StartedUtc, TimeSpan Duration, bool ToRecycleBin, IReadOnlyList<CleanedItem> Items, bool Interrupted = false)
{
    public long FreedBytes => Items.Sum(i => i.FreedBytes);
    public int Removed => Items.Sum(i => i.Removed);
    public int Failed => Items.Sum(i => i.Failed);
    public IEnumerable<CleanedItem> Skipped => Items.Where(i => i.SkippedBecause is not null);
}

/// <summary>
/// Second phase: cleans the candidates you chose. Right before each delete it asks again whether the app is
/// open and re-checks every single path with <see cref="SafetyPolicy"/>; a link is never followed or removed.
/// </summary>
public sealed class Cleaner
{
    private readonly PathEnvironment _env;
    private readonly SafetyPolicy _policy;
    private readonly IRecycler _recycler;
    private readonly IAppProbe _probe;
    private readonly Scanner _scanner;
    private readonly Func<DateTime> _now;

    public Cleaner(PathEnvironment env, IRecycler recycler, IAppProbe probe, Func<DateTime>? now = null)
    {
        _env = env;
        _policy = new SafetyPolicy(env);
        _recycler = recycler;
        _probe = probe;
        _now = now ?? (() => DateTime.UtcNow);
        _scanner = new Scanner(env, probe, _now);
    }

    public CleanResult Clean(IEnumerable<Candidate> chosen, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var started = _now();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var items = new List<CleanedItem>();
        var sent = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        bool cut = false;
        foreach (var c in chosen)
        {
            if (ct.IsCancellationRequested) { cut = true; break; }
            progress?.Report(c.Rule.LocalizedLabel);
            items.Add(CleanOne(c, sent, ct, ref cut));
        }
        // an interruption stops between two batches, never in the middle of one, and keeps what was done for the report;
        // a Ctrl+C that came when nothing was left to do is no interruption
        return new CleanResult(started, watch.Elapsed, _recycler is RecycleBin, items, cut);
    }

    private static string DriveOf(string path) => Path.GetPathRoot(path) ?? "";

    /// <summary>At most this many paths go to the Recycle Bin in one call.</summary>
    public const int BatchSize = 64;

    /// <param name="sent">Bytes this run moved to the Recycle Bin so far, per drive: one run must not overflow the bin,
    /// or Windows would delete the oldest things in it (this run's own included) for good.</param>
    private CleanedItem CleanOne(Candidate c, Dictionary<string, long> sent, CancellationToken ct, ref bool cut)
    {
        string label = c.Rule.LocalizedLabel;
        if (c.Rule.Admin && !_env.IsElevated)
            return new CleanedItem(c.Id, label, c.Level, 0, 0, 0, "needs administrator rights", []);
        var open = _probe.OpenApps(c);
        if (open.Count > 0)
            return new CleanedItem(c.Id, label, c.Level, 0, 0, 0, "open: " + string.Join(", ", open), []);

        long freed = 0;
        int removed = 0, failed = 0;
        var problems = new List<string>();
        var cutoff = _now() - TimeSpan.FromHours(c.Rule.MinAgeHours);

        // Paths wait here in small batches: one shell call per batch is much faster than one per file (a %TEMP% with
        // thousands of entries), and each path is still checked by the policy right before its batch goes.
        var batch = new List<(string Path, string Scope, Measurement Size)>();

        // The policy check, and whether the bin can take it given what this run already put there. Null: it may go.
        string? Check(string path, string scope, Measurement m)
        {
            var why = _policy.WhyRefused(path, scope, c.Rule.Kind);
            if (why is not null) return why;
            // the bin would delete it for good instead (or ask in a dialog): leave it and say why
            return _recycler.CannotTake(path, sent.GetValueOrDefault(DriveOf(path)) + m.Bytes);
        }

        void Moved(string path, Measurement m)
        {
            removed++;
            freed += m.Bytes;
            sent[DriveOf(path)] = sent.GetValueOrDefault(DriveOf(path)) + m.Bytes;
        }

        void Flush()
        {
            var go = new List<(string Path, string Scope, Measurement Size)>();
            long queued = 0;
            foreach (var (path, scope, m) in batch)
            {
                // what is already queued in this batch counts as sent, so a batch cannot overflow the bin either
                var why = Check(path, scope, m with { Bytes = m.Bytes + queued });
                if (why is "gone") continue;
                if (why is not null) { failed++; problems.Add($"refused ({why}): {path}"); continue; }
                go.Add((path, scope, m));
                queued += m.Bytes;
            }
            batch.Clear();
            if (go.Count == 0) return;
            var errors = _recycler.RecycleMany(go.Select(g => g.Path).ToList());
            for (int k = 0; k < go.Count; k++)
            {
                var (path, scope, m) = go[k];
                if (errors[k] is null) { Moved(path, m); continue; }
                // The shell stops a batch at the first file it cannot move. What is still there gets a move of its
                // own, so one file in use does not keep the rest of its batch, and is checked again first: time
                // has passed since the batch was checked.
                if (!Path.Exists(path)) { Moved(path, m); continue; } // gone after all: the shell moved it before it stopped
                var why = Check(path, scope, m);
                if (why is "gone") continue;
                if (why is not null) { failed++; problems.Add($"refused ({why}): {path}"); continue; }
                var err = _recycler.Recycle(path);
                if (err is null) { Moved(path, m); continue; }
                failed++;
                problems.Add($"{err}: {path}");
            }
        }

        void Remove(string path, string scope, Measurement m)
        {
            batch.Add((path, scope, m));
            if (batch.Count >= BatchSize) Flush();
        }

        bool stopped = false; // Ctrl+C left something of this item undone
        foreach (var target in c.Targets)
        {
            if (ct.IsCancellationRequested) { stopped = true; break; }
            if (c.Rule.Kind == CleanKind.Paths)
            {
                if (!Path.Exists(target)) continue;
                Remove(target, target, FileSystem.Measure(target));
                continue;
            }
            // contents: every child is checked on its own below, including every folder above it up to the allowed place
            if (!Directory.Exists(target) || FileSystem.IsLink(target)) continue;
            foreach (var child in FileSystem.Children(target))
            {
                if (ct.IsCancellationRequested) { stopped = true; break; }
                if (FileSystem.IsLink(child)) continue; // links are neither followed nor removed
                var m = FileSystem.Measure(child.FullName);
                if (c.Rule.MinAgeHours > 0 && Scanner.Newest(child, m) > cutoff) continue;
                Remove(child.FullName, target, m);
            }
            if (stopped) break;
            Flush(); // a target's batch goes before the next target is looked at
        }
        if (stopped) batch.Clear(); // what has not gone yet stays
        else Flush();
        if (stopped) cut = true;
        return new CleanedItem(c.Id, label, c.Level, freed, removed, failed, null, problems);
    }
}
