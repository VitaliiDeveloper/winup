namespace Winup.Core;

/// <summary>A running process: its name (without .exe) and its command line, or null when it cannot be read.</summary>
public sealed record RunningProcess(string Name, string? CommandLine);

/// <summary>Which running processes keep a rule's files busy.</summary>
public static class BusyProcesses
{
    /// <summary>
    /// A process named in the rule counts. When the rule also names command lines (node runs much more than npm),
    /// only a process whose command line contains one of them counts, and so does one whose command line cannot be read.
    /// </summary>
    public static IEnumerable<RunningProcess> Find(Rule rule, IEnumerable<RunningProcess> running) =>
        running.Where(p => rule.Processes.Contains(p.Name, StringComparer.OrdinalIgnoreCase) &&
                           (rule.CommandLines.Count == 0 || p.CommandLine is null ||
                            rule.CommandLines.Any(s => p.CommandLine.Contains(s, StringComparison.OrdinalIgnoreCase))));
}
