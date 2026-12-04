using AsyaWave.Core.Models;

namespace AsyaWave.Core.Compiler;

public enum DropVerdict
{
    Neutral,
    Accept,
    Reject
}

public readonly record struct DropCheckResult(DropVerdict Verdict, string Message);

/// <summary>
/// Pure drop-validation rules (modeled on ClashAndroid's drag_rules.dart) shared by
/// target card highlight/reject-shake animations, floating ghost pill badges, final drop execution,
/// and automated tests.
/// </summary>
public static class DragDropRules
{
    public static DropCheckResult EvaluateMemberDropOnGroup(
        WorkspaceSnapshot ws,
        string memberId,
        string? fromGroupId,
        bool isGroup,
        bool isBuiltin,
        string targetGroupId)
    {
        var target = ws.Groups.FirstOrDefault(g => string.Equals(g.Id, targetGroupId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
            return new DropCheckResult(DropVerdict.Reject, "目标策略组不存在");

        // Dragging back onto the exact source group is a harmless no-op (neutral cancel, not an error)
        if (!string.IsNullOrEmpty(fromGroupId) &&
            string.Equals(fromGroupId, target.Id, StringComparison.OrdinalIgnoreCase))
            return new DropCheckResult(DropVerdict.Neutral, $"已在「{target.Name}」中");

        // Relay groups ONLY accept raw proxy nodes (never nested groups or DIRECT/REJECT)
        if (target.Type == ProxyGroupType.Relay)
        {
            if (isGroup || isBuiltin)
                return new DropCheckResult(DropVerdict.Reject, "链式代理组仅支持代理节点");

            if (target.MemberIds.Any(m => string.Equals(m, memberId, StringComparison.OrdinalIgnoreCase)))
                return new DropCheckResult(DropVerdict.Reject, $"「{target.Name}」中已有此节点");

            return new DropCheckResult(DropVerdict.Accept, $"加入链式组「{target.Name}」");
        }

        // Duplicate check in any standard strategy group
        if (target.MemberIds.Any(m => string.Equals(m, memberId, StringComparison.OrdinalIgnoreCase)))
            return new DropCheckResult(DropVerdict.Reject, $"「{target.Name}」中已有该成员");

        // Nested strategy group checks
        if (isGroup)
        {
            if (target.Type != ProxyGroupType.Select)
                return new DropCheckResult(DropVerdict.Reject, "仅手动选择组 (SELECT) 可嵌套策略组");

            if (MihomoConfigCompiler.WouldCreateGroupCycle(ws, target.Id, memberId))
                return new DropCheckResult(DropVerdict.Reject, "禁止策略组循环引用");
        }

        string verb = string.IsNullOrEmpty(fromGroupId) ? "加入" : "移至";
        return new DropCheckResult(DropVerdict.Accept, $"{verb}「{target.Name}」");
    }

    public static DropCheckResult EvaluateMemberDropOnNodePool(WorkspaceSnapshot ws, string? fromGroupId)
    {
        if (string.IsNullOrEmpty(fromGroupId))
            return new DropCheckResult(DropVerdict.Neutral, "节点池");

        var srcName = ws.Groups.FirstOrDefault(g => string.Equals(g.Id, fromGroupId, StringComparison.OrdinalIgnoreCase))?.Name ?? "原策略组";
        return new DropCheckResult(DropVerdict.Accept, $"从「{srcName}」移出（保留节点）");
    }

    public static DropCheckResult EvaluateRuleDropOnTarget(WorkspaceSnapshot ws, string ruleId, string targetId)
    {
        var rule = ws.Rules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
        if (rule is null)
            return new DropCheckResult(DropVerdict.Reject, "规则不存在");

        if (string.Equals(targetId, "ALL", StringComparison.OrdinalIgnoreCase))
            return new DropCheckResult(DropVerdict.Reject, "请拖放到具体策略组或 DIRECT / REJECT");

        if (string.Equals(rule.TargetId, targetId, StringComparison.OrdinalIgnoreCase))
            return new DropCheckResult(DropVerdict.Neutral, string.Empty);

        string targetName = targetId is "DIRECT" or "REJECT"
            ? targetId
            : ws.Groups.FirstOrDefault(g => string.Equals(g.Id, targetId, StringComparison.OrdinalIgnoreCase))?.Name ?? targetId;

        return new DropCheckResult(DropVerdict.Accept, $"改挂至「{targetName}」");
    }

    public static DropCheckResult EvaluateRuleReorder(WorkspaceSnapshot ws, string sourceRuleId, string targetRuleId)
    {
        if (string.Equals(sourceRuleId, targetRuleId, StringComparison.OrdinalIgnoreCase))
            return new DropCheckResult(DropVerdict.Neutral, "当前位置");

        var src = ws.Rules.FirstOrDefault(r => string.Equals(r.Id, sourceRuleId, StringComparison.OrdinalIgnoreCase));
        var dst = ws.Rules.FirstOrDefault(r => string.Equals(r.Id, targetRuleId, StringComparison.OrdinalIgnoreCase));
        if (src is null || dst is null)
            return new DropCheckResult(DropVerdict.Reject, "规则不存在");

        if (src.Zone == RuleZone.Terminal || dst.Zone == RuleZone.Terminal)
            return new DropCheckResult(DropVerdict.Reject, "MATCH 兜底规则始终锁定在底部");

        if (src.Zone != dst.Zone)
            return new DropCheckResult(DropVerdict.Reject, "仅支持在同一优先级分区内拖拽排序");

        return new DropCheckResult(DropVerdict.Accept, "调整至此处优先级");
    }
}
