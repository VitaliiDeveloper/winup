using Winup.Cli;

namespace Winup.Tests;

[Collection("Loc")] // Loc.Lang is global
public class CliAndTextTests
{
    private static (int code, string output) Run(Fixture f, string input, params string[] args) => Run(f, f.Bin, default, input, args);

    private static (int code, string output) Run(Fixture f, IRecycler bin, CancellationToken cancel, string input, params string[] args)
    {
        var o = new StringWriter();
        var cli = new CommandLine(f.Env, bin, f.Probe, o, new StringReader(input), interactive: input.Length > 0, color: false, cancel: cancel);
        var code = cli.Run(args);
        Loc.Lang = "en";
        return (code, o.ToString());
    }

    [Fact]
    public void No_command_prints_help_and_exits_2()
    {
        using var f = new Fixture();
        var (code, output) = Run(f, "");
        Assert.Equal(2, code);
        Assert.Contains("winup check", output);
    }

    [Fact]
    public void Bad_options_and_unknown_commands()
    {
        using var f = new Fixture();
        Assert.Equal(2, Run(f, "", "--level", "huge", "check").code);
        Assert.Equal(2, Run(f, "", "--lang", "xx", "check").code);
        Assert.Equal(1, Run(f, "", "bogus").code);
    }

    [Theory]
    [InlineData("en", "What can be cleaned")]
    [InlineData("uk", "Що можна почистити")]
    public void Check_lists_candidates_in_every_language_and_deletes_nothing(string lang, string header)
    {
        using var f = new Fixture();
        var before = f.Snapshot();
        var (code, output) = Run(f, "", "check", "--lang", lang);
        Assert.Equal(0, code);
        Assert.Contains(header, output);
        Assert.Equal(before, f.Snapshot());
    }

    [Fact]
    public void Check_then_pick_then_no_changes_nothing()
    {
        using var f = new Fixture();
        var before = f.Snapshot();
        var (_, output) = Run(f, "1-3\nn\n", "check");
        Assert.Contains("Nothing was changed.", output);
        Assert.Equal(before, f.Snapshot());
    }

    [Fact]
    public void Check_then_pick_a_level_then_yes_cleans_that_level()
    {
        using var f = new Fixture();
        var (_, output) = Run(f, "safe\ny\n", "check");
        Assert.Contains("Moved to the Recycle Bin", output);
        Assert.False(File.Exists(f.P(Fixture.SafeDeletes[2])));
        Assert.True(Directory.Exists(f.P(Fixture.StandardDeletes[0])));
    }

    [Fact]
    public void Clean_without_yes_in_a_script_asks_for_it()
    {
        using var f = new Fixture();
        var before = f.Snapshot();
        var (code, _) = Run(f, "", "clean");
        Assert.Equal(2, code);
        Assert.Equal(before, f.Snapshot());
    }

    [Fact]
    public void Demo_lists_sample_data_and_its_cleanup_changes_nothing()
    {
        using var f = new Fixture();
        var before = f.Snapshot();
        var (code, output) = Run(f, "", "clean", "--demo", "--yes", "--level", "aggressive");
        Assert.Equal(0, code);
        Assert.Contains("Visual Studio Code caches", output);
        Assert.Contains("Nothing was changed.", output);
        Assert.Equal(before, f.Snapshot());
        Assert.Empty(f.Bin.Recycled);
        Assert.False(Directory.Exists(f.Env.DataDir)); // no report or history either
    }

    [Fact]
    public void Pick_understands_numbers_ranges_and_levels()
    {
        using var f = new Fixture();
        var shown = f.Check().ToList();
        Assert.Equal(3, CommandLine.Pick("1, 2-3", shown).Count);
        Assert.Equal(shown.Count(c => c.InLevel(Level.Safe)), CommandLine.Pick("safe", shown).Count);
        Assert.Empty(CommandLine.Pick("", shown));
        Assert.Empty(CommandLine.Pick("999", shown));
    }

    [Fact]
    public void A_range_leaves_out_manual_items_which_go_only_by_their_own_number()
    {
        using var f = new Fixture();
        var shown = f.Check().Where(c => c.Bytes > 0 || c.NeedsAdmin).ToList();
        int nuget = shown.FindIndex(c => c.Id == "dev.nuget_packages") + 1;
        Assert.True(nuget > 0);

        var leftOut = new List<Candidate>();
        var all = CommandLine.Pick($"1-{shown.Count}", shown, leftOut);
        Assert.DoesNotContain(all, c => c.Rule.Manual);
        Assert.Contains(leftOut, c => c.Id == "dev.nuget_packages");

        Assert.Contains(CommandLine.Pick($"{nuget}", shown), c => c.Id == "dev.nuget_packages");
        Assert.Contains(CommandLine.Pick($"{nuget}-{nuget}", shown), c => c.Id == "dev.nuget_packages");
    }

    [Fact]
    public void Check_says_which_manual_items_a_range_left_out()
    {
        using var f = new Fixture();
        var (_, output) = Run(f, "1-99\nn\n", "check");
        Assert.Contains("pick it by its own number", output);
    }

    [Fact]
    public void Clean_exits_0_when_everything_chosen_was_cleaned()
    {
        using var f = new Fixture();
        Assert.Equal(0, Run(f, "", "clean", "--yes").code);
    }

    [Fact]
    public void Clean_exits_3_when_a_chosen_item_could_not_be_cleaned()
    {
        using var f = new Fixture();
        var (code, _) = Run(f, new RefusingBin(), default, "", "clean", "--yes");
        Assert.Equal(3, code);
    }

    [Fact]
    public void Interrupted_cleanup_stops_writes_its_report_and_exits_130()
    {
        using var f = new Fixture();
        using var cts = new CancellationTokenSource();
        var bin = new CancellingBin(f.Bin, cts);
        var (code, output) = Run(f, bin, cts.Token, "", "clean", "--yes");
        Assert.Equal(130, code);
        Assert.Contains("Interrupted", output);
        Assert.Single(f.Bin.Recycled); // nothing after the interruption
        var history = new HistoryStore(f.Env).Load();
        Assert.Single(history);
        Assert.Contains("Interrupted", File.ReadAllText(history[0].Report!));
    }

    [Fact]
    public void Only_one_cleanup_runs_at_a_time()
    {
        using var f = new Fixture();
        using (var held = RunLock.TryAcquire(f.Env))
        {
            Assert.NotNull(held);
            Assert.Null(RunLock.TryAcquire(f.Env));
            var before = f.Snapshot();
            var (code, output) = Run(f, "", "clean", "--yes");
            Assert.Equal(1, code);
            Assert.Contains("Another winup is cleaning", output);
            Assert.Equal(before, f.Snapshot());
        }
        using var again = RunLock.TryAcquire(f.Env);
        Assert.NotNull(again);
    }

    private sealed class RefusingBin : IRecycler
    {
        public string? Recycle(string path) => "in use";
    }

    /// <summary>Moves the first batch, then presses Ctrl+C.</summary>
    private sealed class CancellingBin(IRecycler inner, CancellationTokenSource cts) : IRecycler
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
    public void A_picked_item_skipped_because_its_app_is_open_exits_3()
    {
        using var f = new Fixture();
        f.Probe.Running.Add("Code");
        var shown = f.Check().Where(c => c.Bytes > 0 || c.NeedsAdmin).ToList();
        int code = shown.FindIndex(c => c.Id == "apps.electron.visualstudiocode") + 1;
        var (exit, output) = Run(f, $"{code}\n", "check");
        Assert.Contains("Skipped", output);
        Assert.Equal(3, exit);
    }

    [Fact]
    public void A_folder_winup_cannot_write_is_not_called_another_winup()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(Path.GetDirectoryName(f.Env.DataDir)!);
        File.WriteAllText(f.Env.DataDir, "a file where winup's folder should be");
        Assert.ThrowsAny<IOException>(() => RunLock.TryAcquire(f.Env));
        var (exit, output) = Run(f, "", "clean", "--yes");
        Assert.Equal(1, exit);
        Assert.DoesNotContain("Another winup", output);
        Assert.Contains(f.Env.DataDir, output);
    }

    [Fact]
    public void Every_text_the_code_shows_is_in_strings_json()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "winup.slnx"))) root = Path.GetDirectoryName(root)!;
        var keys = new HashSet<string>(Loc.Keys);
        var literal = new System.Text.RegularExpressions.Regex(@"Loc\.[TF]\(\s*""((?:[^""\\]|\\.)*)""");
        var missing = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(p => literal.Matches(File.ReadAllText(p)).Select(m => System.Text.RegularExpressions.Regex.Unescape(m.Groups[1].Value)))
            .Where(k => !keys.Contains(k)).Distinct().ToList();
        Assert.True(missing.Count == 0, "not in strings.json: " + string.Join(" | ", missing));
    }

    [Fact]
    public void Every_string_has_ukrainian()
    {
        var rules = RuleSet.LoadDefault().Rules;
        var keys = rules.SelectMany(r => new[] { r.Label, r.Note }).OfType<string>()
            .Concat(["{0} caches", "{0} cache", "safe", "standard", "aggressive", "B", "KB", "MB", "GB", "TB"])
            .Concat(Loc.Keys);
        var missing = Loc.Missing(keys).ToList();
        Assert.True(missing.Count == 0, "missing translations: " + string.Join(" | ", missing));
    }
}
