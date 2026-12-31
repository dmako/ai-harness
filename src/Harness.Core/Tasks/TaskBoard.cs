using Harness.Core.Memory;

namespace Harness.Core.Tasks;

/// <summary>
/// How harness ui's Board shows a project's tasks: <paramref name="Sort"/> orders the cards in every column,
/// done tasks finished more than <paramref name="HideDoneDays"/> days ago are left out, and
/// <paramref name="Blueprint"/> ("" all, "—" none) keeps one blueprint's tasks.
/// </summary>
public sealed record BoardSettings(string Sort = "priority", int HideDoneDays = 7, string Blueprint = "");

/// <summary>A Board column: one task status and its cards, in order.</summary>
public sealed record BoardColumn(string Status, IReadOnlyList<TaskRecord> Tasks);

/// <summary>
/// A Board column of items that each carry a task (a workspace's Board: a member's task with its project), in order.
/// </summary>
public sealed record BoardColumn<T>(string Status, IReadOnlyList<T> Items);

/// <summary>
/// The Board's columns and its choices: a column per status in the order work moves through them, blocked last.
/// Deferred tasks are not on the Board for now: a person sets a task aside ('harness tasks defer' or the task's
/// dialog in harness ui), and Work › Tasks lists them.
/// </summary>
public static class TaskBoard
{
    public static IReadOnlyList<string> Statuses { get; } =
    ["backlog", "ready", "claimed", "in_progress", "review", "done", "blocked"];

    /// <summary>priority (highest first), id, name (title), created and changed (newest first).</summary>
    public static IReadOnlyList<string> Sorts { get; } = ["priority", "id", "name", "created", "changed"];

    public static IReadOnlyList<int> HideDoneDays { get; } = [1, 3, 7, 14];

    public static BoardSettings Defaults { get; } = new();

    /// <summary>A sort the Board offers, or an error naming those it does.</summary>
    public static string ValidSort(string sort) =>
        Sorts.Contains(sort)
            ? sort
            : throw new ArgumentException(
                $"unknown sort {TaskWorkflow.Quote(sort)}: use one of {string.Join(", ", Sorts)}"
            );

    /// <summary>A done-age the Board offers, or an error naming those it does.</summary>
    public static int ValidHideDoneDays(int days) =>
        HideDoneDays.Contains(days)
            ? days
            : throw new ArgumentException(
                $"hide done tasks older than {days} days: use one of {string.Join(", ", HideDoneDays)}"
            );

    /// <summary>
    /// Every shown status's column, each of its tasks in exactly one (its status's), sorted by
    /// <paramref name="settings"/>; a done task whose completion (else its last change) is older than the done-age
    /// is left out, and so is every deferred one (it has no column).
    /// </summary>
    public static IReadOnlyList<BoardColumn> Columns(
        IReadOnlyList<TaskRecord> tasks,
        BoardSettings settings,
        DateTimeOffset now
    ) => [.. Columns(tasks, t => t, settings, now).Select(column => new BoardColumn(column.Status, column.Items))];

    /// <summary>
    /// <see cref="Columns(IReadOnlyList{TaskRecord}, BoardSettings, DateTimeOffset)"/> for items that each carry a
    /// task (<paramref name="task"/>), such as the tasks of every member of a workspace: the same columns, filters
    /// and order. Items whose tasks sort alike keep the order they were given in.
    /// </summary>
    public static IReadOnlyList<BoardColumn<T>> Columns<T>(
        IReadOnlyList<T> items,
        Func<T, TaskRecord> task,
        BoardSettings settings,
        DateTimeOffset now
    )
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(settings);
        var cutoff = new MemoryTimestamp(now.AddDays(-settings.HideDoneDays));
        var kept = items
            .Where(i =>
                settings.Blueprint.Length is 0
                || (task(i).Definition.Blueprint is { Length: > 0 } b ? b : "—") == settings.Blueprint
            )
            .Where(i => task(i) is var t && (t.Status is not "done" || (t.CompletedAt ?? t.UpdatedAt) >= cutoff))
            .ToArray();
        return Statuses
            .Select(status => new BoardColumn<T>(
                status,
                Sorted(kept.Where(i => task(i).Status == status), task, settings.Sort)
            ))
            .ToArray();
    }

    private static T[] Sorted<T>(IEnumerable<T> items, Func<T, TaskRecord> task, string sort) =>
        sort switch
        {
            "id" => [.. items.OrderBy(i => task(i).Id, StringComparer.Ordinal)],
            "name" =>
            [
                .. items
                    .OrderBy(i => task(i).Definition.Title, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(i => task(i).Id, StringComparer.Ordinal),
            ],
            "created" =>
            [
                .. items.OrderByDescending(i => task(i).CreatedAt).ThenBy(i => task(i).Id, StringComparer.Ordinal),
            ],
            "changed" =>
            [
                .. items.OrderByDescending(i => task(i).UpdatedAt).ThenBy(i => task(i).Id, StringComparer.Ordinal),
            ],
            _ =>
            [
                .. items
                    .OrderBy(i => TaskWorkflow.PriorityRank(task(i).Definition.Priority))
                    .ThenBy(i => task(i).Ordinal)
                    .ThenBy(i => task(i).Id, StringComparer.Ordinal),
            ],
        };
}
