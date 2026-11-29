namespace Winup.Tests;

public class CleanupTests
{
    private static IEnumerable<string> Deleted(Fixture f, SortedSet<string> before) =>
        before.Except(f.Snapshot(), StringComparer.OrdinalIgnoreCase);

    private static void AssertExactly(Fixture f, SortedSet<string> before, IEnumerable<string> expected)
    {
        var exp = expected.ToList();
        foreach (var e in exp) Assert.False(Path.Exists(f.P(e)), "should be deleted: " + e);
        foreach (var p in Fixture.Precious) Assert.True(File.Exists(f.P(p)), "must survive: " + p);
        var extra = Deleted(f, before).Where(d => !exp.Any(e => d.Equals(e, StringComparison.OrdinalIgnoreCase) || d.StartsWith(e + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
        Assert.True(extra.Count == 0, "deleted unexpectedly: " + string.Join(", ", extra));
    }

    [Fact]
    public void Check_changes_nothing()
    {
        using var f = new Fixture();
        var before = f.Snapshot();
        var found = f.Check();
        Assert.NotEmpty(found);
        Assert.Equal(before, f.Snapshot());
        Assert.Empty(f.Bin.Recycled);
    }

    [Theory]
    [InlineData(Level.Safe)]
    [InlineData(Level.Standard)]
    [InlineData(Level.Aggressive)]
    public void Each_level_deletes_exactly_its_set(Level level)
    {
        using var f = new Fixture();
        var before = f.Snapshot();
        var chosen = f.Check().Where(c => c.InLevel(level)).ToList();
        var result = f.Cleaner().Clean(chosen);
        var expected = Fixture.SafeDeletes.AsEnumerable();
        if (level >= Level.Standard) expected = expected.Concat(Fixture.StandardDeletes);
        if (level >= Level.Aggressive) expected = expected.Concat(Fixture.AggressiveDeletes);
        AssertExactly(f, before, expected);
        Assert.True(result.FreedBytes > 0);
    }

    [Fact]
    public void Junction_inside_a_cache_is_neither_followed_nor_removed()
    {
        using var f = new Fixture();
        f.Cleaner().Clean(f.Check().Where(c => c.Id == "gpu.directx"));
        Assert.True(File.Exists(Path.Combine(f.Elsewhere, "precious.txt")));
        Assert.True(Directory.Exists(Path.Combine(f.L, "D3DSCache", "link-out")));
        Assert.False(File.Exists(Path.Combine(f.L, "D3DSCache", "shader1")));
    }

    [Fact]
    public void Folder_on_the_way_being_a_junction_means_nothing_is_found_or_deleted()
    {
        using var f = new Fixture();
        var target = Path.Combine(f.Elsewhere, "amd");
        Directory.CreateDirectory(Path.Combine(target, "DxCache"));
        f.Pad(Path.Combine(target, "DxCache", "big.bin"), 3);
        Fixture.Junction(Path.Combine(f.L, "AMD"), target);
        Assert.DoesNotContain(f.Check(), c => c.Id == "gpu.amd");
        Assert.True(File.Exists(Path.Combine(target, "DxCache", "big.bin")));
    }

    [Fact]
    public void Paths_are_checked_again_right_before_deleting()
    {
        using var f = new Fixture();
        var chosen = f.Check().Where(c => c.Id == "gpu.nvidia").ToList();
        Assert.Single(chosen);
        // between check and clean, the cache folder is swapped for a junction to precious data
        var dx = Path.Combine(f.L, "NVIDIA", "DXCache");
        Directory.Delete(dx, true);
        var precious = Path.Combine(f.Elsewhere, "swap");
        Directory.CreateDirectory(precious);
        File.WriteAllText(Path.Combine(precious, "keep.txt"), "x");
        Fixture.Junction(dx, precious);
        f.Cleaner().Clean(chosen);
        Assert.True(File.Exists(Path.Combine(precious, "keep.txt")));
    }

    [Fact]
    public void Open_app_is_skipped_at_check_and_at_clean()
    {
        using var f = new Fixture();
        f.Probe.Running.Add("Code");
        var code = f.Check().Single(c => c.Id == "apps.electron.visualstudiocode");
        Assert.False(code.Selectable);
        Assert.False(code.InLevel(Level.Aggressive));
        f.Probe.Running.Clear();
        var fresh = f.Check().Single(c => c.Id == "apps.electron.visualstudiocode");
        f.Probe.Running.Add("Code"); // opened after the check
        var result = f.Cleaner().Clean([fresh]);
        Assert.StartsWith("open:", result.Items.Single().SkippedBecause);
        Assert.True(Directory.Exists(Path.Combine(f.R, "Code", "Cache", "Cache_Data")));
    }

    [Theory]
    [InlineData("dev.npm", "node")]
    [InlineData("dev.npx", "node")]      // MCP servers started with npx run from there
    [InlineData("dev.yarn", "node")]
    [InlineData("dev.pip", "pip")]
    [InlineData("dev.go", "go")]
    [InlineData("dev.nuget_http", "dotnet")]
    public void A_developer_cache_is_skipped_while_its_tool_runs(string id, string process)
    {
        using var f = new Fixture();
        foreach (var rel in new[] { @"npm-cache\_npx\abc", @"Yarn\Cache\v6", @"go-build\00", @"NuGet\v3-cache\x" })
            f.Pad(Path.Combine(f.L, rel, "f0"), 2);
        Assert.True(f.Check().Single(c => c.Id == id).Selectable);
        f.Probe.Running.Add(process);
        var busy = f.Check().Single(c => c.Id == id);
        Assert.False(busy.Selectable);
        Assert.Contains(process, busy.OpenApps);
    }

    [Theory]
    [InlineData("dev.npx", "node", @"node C:\Users\me\AppData\Local\npm-cache\_npx\6583\node_modules\.bin\..\server\index.js", true)]
    [InlineData("dev.npx", "node", @"node.exe C:\Program Files\nodejs\node_modules\npm\bin\npx-cli.js -y @scope/server", true)]
    [InlineData("dev.npx", "node", @"node C:\Users\me\Code\site\server.js", false)]
    [InlineData("dev.npm", "node", @"node.exe C:\Program Files\nodejs\node_modules\npm\bin\npm-cli.js install", true)]
    [InlineData("dev.npm", "node", @"node C:\Users\me\Code\site\server.js", false)]
    // npx stays running as the parent of the MCP server it started, long after it last touched npm's cache
    [InlineData("dev.npm", "node", @"node.exe C:\Program Files\nodejs\node_modules\npm\bin\npx-cli.js -y @scope/server", false)]
    [InlineData("dev.pip", "python", @"python -m pip install requests", true)]
    [InlineData("dev.pip", "python", @"python manage.py runserver", false)]
    public void A_cache_is_skipped_only_while_a_process_runs_what_uses_it(string id, string process, string commandLine, bool busy)
    {
        using var f = new Fixture();
        f.Pad(Path.Combine(f.L, @"npm-cache\_npx\abc\f0"), 2);
        f.Probe.CommandLines.Add((process, commandLine));
        Assert.Equal(!busy, f.Check().Single(c => c.Id == id).Selectable);
    }

    [Fact]
    public void A_path_left_by_a_batch_is_checked_again_before_it_is_moved_alone()
    {
        using var f = new Fixture();
        var code = f.Check().Single(c => c.Id == "apps.electron.visualstudiocode");
        // the batch fails and, before the one-by-one retry, a queued folder is swapped for a junction
        var bin = new SwappingBin(f.Bin, Path.Combine(f.Elsewhere, "swap"));
        var item = new Cleaner(f.Env, bin, f.Probe, () => f.Now).Clean([code]).Items.Single();
        Assert.Contains(item.Problems, p => p.Contains("link or junction"));
        Assert.DoesNotContain(f.Bin.Recycled, p => bin.Swapped.Contains(p));
    }

    /// <summary>Moves nothing in a batch; replaces each folder it was given with a junction to elsewhere.</summary>
    private sealed class SwappingBin(FakeBin inner, string elsewhere) : IRecycler
    {
        public List<string> Swapped { get; } = [];
        public string? Recycle(string path) => inner.Recycle(path);
        public IReadOnlyList<string?> RecycleMany(IReadOnlyList<string> paths)
        {
            foreach (var p in paths.Where(Directory.Exists))
            {
                Directory.Delete(p, true);
                Fixture.Junction(p, elsewhere);
                Swapped.Add(p);
            }
            return paths.Select(_ => (string?)"busy").ToList();
        }
    }

    [Fact]
    public void One_run_never_puts_more_in_the_Recycle_Bin_than_it_holds()
    {
        using var f = new Fixture();
        f.Bin.MaxBytes = 7 * 1024 * 1024; // the 6 MB blob and the 2 MB installer fit one at a time, not together
        var chosen = f.Check().Where(c => c.Id == "temp.user" || c.Rule.LabelArg == "SomeApp").ToList();
        var result = f.Cleaner().Clean(chosen);
        Assert.Contains(result.Items, i => i.Problems.Any(p => p.Contains("too big for the Recycle Bin")));
        Assert.True(File.Exists(Path.Combine(f.R, "SomeApp", "Cache", "blob")) || File.Exists(Path.Combine(f.L, "Temp", "old-installer.tmp")));
    }

    [Fact]
    public void A_batch_holds_at_most_64_paths()
    {
        using var f = new Fixture();
        for (int k = 0; k < 70; k++) f.Make($@"Users\me\AppData\Local\Temp\old{k}.tmp", 0);
        foreach (var p in Directory.GetFiles(Path.Combine(f.L, "Temp"), "old*.tmp")) File.SetLastWriteTimeUtc(p, f.Now.AddDays(-3));
        var bin = new BatchCountingBin(f.Bin);
        new Cleaner(f.Env, bin, f.Probe, () => f.Now).Clean([f.Check().Single(c => c.Id == "temp.user")]);
        Assert.Equal([64, 8], bin.Batches); // 70 + old-installer.tmp + old-dir
    }

    [Fact]
    public void Ctrl_C_during_the_last_batch_is_no_interruption()
    {
        using var f = new Fixture();
        using var cts = new CancellationTokenSource();
        var dumps = f.Check().Single(c => c.Id == "dumps.apps"); // one file, one batch
        var result = new Cleaner(f.Env, new CancelAfterBatchBin(f.Bin, cts), f.Probe, () => f.Now).Clean([dumps], null, cts.Token);
        Assert.False(result.Interrupted);
        Assert.Equal(1, result.Removed);
    }

    private sealed class CancelAfterBatchBin(FakeBin inner, CancellationTokenSource cts) : IRecycler
    {
        public string? Recycle(string path) => inner.Recycle(path);
        public IReadOnlyList<string?> RecycleMany(IReadOnlyList<string> paths)
        {
            var r = paths.Select(inner.Recycle).ToList();
            cts.Cancel();
            return r;
        }
    }

    [Fact]
    public void A_command_line_that_cannot_be_read_counts_as_busy()
    {
        using var f = new Fixture();
        f.Pad(Path.Combine(f.L, @"npm-cache\_npx\abc\f0"), 2);
        f.Probe.CommandLines.Add(("node", null)); // another user's or an elevated process
        Assert.False(f.Check().Single(c => c.Id == "dev.npx").Selectable);
    }

    [Fact]
    public void Admin_rules_are_listed_but_not_cleaned_without_admin()
    {
        using var f = new Fixture();
        var win = f.Check().Single(c => c.Id == "temp.windows");
        Assert.True(win.NeedsAdmin);
        Assert.False(win.Selectable);
        var result = f.Cleaner().Clean([win]);
        Assert.NotNull(result.Items.Single().SkippedBecause);
        Assert.True(File.Exists(Path.Combine(f.W, "Temp", "old-sys.tmp")));
    }

    [Fact]
    public void Manual_rules_are_never_chosen_by_a_level_but_can_be_picked()
    {
        using var f = new Fixture();
        var nuget = f.Check().Single(c => c.Id == "dev.nuget_packages");
        Assert.True(nuget.Selectable);
        Assert.False(nuget.InLevel(Level.Aggressive));
        f.Cleaner().Clean([nuget]);
        Assert.False(Directory.Exists(Path.Combine(f.U, ".nuget", "packages", "newtonsoft.json")));
        Assert.True(Directory.Exists(Path.Combine(f.U, ".nuget", "packages")));
    }

    [Fact]
    public void Recent_temp_files_stay()
    {
        using var f = new Fixture();
        var temp = f.Check().Single(c => c.Id == "temp.user");
        f.Cleaner().Clean([temp]);
        Assert.True(File.Exists(Path.Combine(f.L, "Temp", "fresh.tmp")));
        Assert.False(File.Exists(Path.Combine(f.L, "Temp", "old-installer.tmp")));
    }

    [Fact]
    public void Unknown_chromium_app_is_found_by_its_folder_layout()
    {
        using var f = new Fixture();
        var some = f.Check().Single(c => c.Rule.LabelArg == "SomeApp");
        Assert.Equal(Level.Safe, some.Level);
        Assert.True(some.Rule.ProbeOpenFiles);
        // with bookmarks it is a browser: aggressive
        f.Make(@"Users\me\AppData\Roaming\SomeApp\Default\Bookmarks", 0);
        Assert.Equal(Level.Aggressive, f.Check().Single(c => c.Rule.LabelArg == "SomeApp").Level);
    }

    [Fact]
    public void Paths_owned_by_a_table_rule_are_not_listed_twice()
    {
        using var f = new Fixture();
        var all = f.Check();
        var targets = all.SelectMany(c => c.Targets).ToList();
        Assert.Equal(targets.Count, targets.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain(all, c => c.Id.StartsWith("apps.found") && c.Rule.LabelArg is "Chrome" or "Code");
    }

    [Fact]
    public void What_is_too_big_for_the_Recycle_Bin_stays_and_says_why()
    {
        using var f = new Fixture();
        f.Bin.MaxBytes = 3 * 1024 * 1024; // the 6 MB blob does not fit
        var some = f.Check().Single(c => c.Rule.LabelArg == "SomeApp");
        var item = f.Cleaner().Clean([some]).Items.Single();
        Assert.True(File.Exists(Path.Combine(f.R, "SomeApp", "Cache", "blob")));
        Assert.Contains(item.Problems, p => p.Contains("too big for the Recycle Bin"));
        Assert.True(item.NotCleaned);
    }

    [Fact]
    public void Things_go_to_the_Recycle_Bin_in_batches()
    {
        using var f = new Fixture();
        var bin = new BatchCountingBin(f.Bin);
        var temp = f.Check().Single(c => c.Id == "temp.user");
        new Cleaner(f.Env, bin, f.Probe, () => f.Now).Clean([temp]);
        Assert.Equal([2], bin.Batches); // old-installer.tmp and old-dir in one go
    }

    private sealed class BatchCountingBin(FakeBin inner) : IRecycler
    {
        public List<int> Batches { get; } = [];
        public string? Recycle(string path) => inner.Recycle(path);
        public IReadOnlyList<string?> RecycleMany(IReadOnlyList<string> paths)
        {
            Batches.Add(paths.Count);
            return paths.Select(inner.Recycle).ToList();
        }
    }

    [Fact]
    public void Reports_older_than_30_days_go_and_at_most_20_stay()
    {
        using var f = new Fixture();
        var store = new HistoryStore(f.Env);
        Directory.CreateDirectory(store.ReportsDir);
        for (int d = 1; d <= 25; d++)
        {
            var old = Path.Combine(store.ReportsDir, $"winup_2026-01-{d:00}_120000.md");
            File.WriteAllText(old, "x");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(d <= 5 ? -40 - d : -d));
        }
        var notOurs = Path.Combine(store.ReportsDir, "notes.txt");
        File.WriteAllText(notOurs, "x");
        File.SetLastWriteTimeUtc(notOurs, DateTime.UtcNow.AddDays(-100));

        var entry = store.Save(f.Cleaner().Clean([]));

        var left = Directory.GetFiles(store.ReportsDir, "winup_*.md");
        Assert.Equal(20, left.Length);
        Assert.Contains(entry.Report, left);
        Assert.DoesNotContain(left, r => File.GetLastWriteTimeUtc(r) < DateTime.UtcNow.AddDays(-30));
        Assert.DoesNotContain(left, r => r.EndsWith("2026-01-25_120000.md")); // the oldest of the recent ones (25 days)
        Assert.True(File.Exists(notOurs));
    }

    [Fact]
    public void History_keeps_its_last_500_runs()
    {
        using var f = new Fixture();
        var store = new HistoryStore(f.Env);
        store.Save(f.Cleaner().Clean([]));
        var line = File.ReadAllLines(store.HistoryFile)[0];
        File.WriteAllLines(store.HistoryFile, Enumerable.Repeat(line, 600));
        store.Save(f.Cleaner().Clean([]));
        Assert.Equal(500, File.ReadAllLines(store.HistoryFile).Length);
    }

    [Fact]
    public void A_cleanup_writes_a_report_and_history()
    {
        using var f = new Fixture();
        var result = f.Cleaner().Clean(f.Check().Where(c => c.InLevel(Level.Safe)));
        var store = new HistoryStore(f.Env);
        var entry = store.Save(result);
        Assert.True(File.Exists(entry.Report));
        Assert.Single(store.Load());
        Assert.StartsWith(f.Root, entry.Report);
    }
}
