namespace AsyaWave.Desktop.Models;

public static class DragFormats
{
    public const string Node = "asyawave/node";
    public const string Member = "asyawave/member";
    public const string Rule = "asyawave/rule";
}

/// <summary>
/// Carried when dragging a node from the left Node Pool or from a strategy group.
/// </summary>
public sealed record NodeDragPayload(string NodeId, string? FromGroupId);

/// <summary>
/// Carried when dragging any member chip (Node, Nested Group, or System Policy) between strategy groups.
/// </summary>
public sealed record MemberDragPayload(string MemberId, string FromGroupId, bool IsGroup, bool IsBuiltin);

/// <summary>
/// Carried when dragging a rule row/chip onto a strategy group card, system policy card, target rail, or another rule row.
/// </summary>
public sealed record RuleDragPayload(string RuleId, string CurrentTargetId, string Zone);
