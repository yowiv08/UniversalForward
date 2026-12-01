using Cronos;

namespace Plugins.UniversalForward;

internal sealed record ChannelScheduleRule
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public string Cron { get; init; } = "";
    public string[] EnableChannelIds { get; init; } = [];
    public string[] DisableChannelIds { get; init; } = [];
    public DateTimeOffset ActiveFromUtc { get; init; }
    public DateTimeOffset? LastProcessedAtUtc { get; init; }
    public ChannelScheduleRun? LastRun { get; init; }
}

internal sealed record ChannelScheduleRun(DateTimeOffset ScheduledAtUtc, DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc, string Status, string Message, ChannelScheduleActionResult[] Actions);

internal sealed record ChannelScheduleActionResult(string ChannelId, bool Enabled, string Status, string Message);
internal sealed record ChannelScheduleAction(string ChannelId, bool Enabled);
internal sealed record ChannelScheduleDue(ChannelScheduleRule Rule, DateTimeOffset ScheduledAtUtc,
    ChannelScheduleAction[] Actions, string? Error);

/// <summary>纯时间计算；实际唤醒、取消和卸载由宿主的定时任务生命周期负责。</summary>
internal static class ChannelScheduleEngine
{
    internal static TimeZoneInfo TimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone(
        "UTC+08:00", TimeSpan.FromHours(8), "UTC+8", "UTC+8");

    internal static CronExpression Parse(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression) || expression.Length > 256
            || expression.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length != 5)
            throw new FormatException("请输入五段 Cron：分钟 小时 日期 月份 星期（不含秒和年份）。");
        try { return CronExpression.Parse(expression, CronFormat.Standard); }
        catch (CronFormatException error) { throw new FormatException("Cron 表达式无效：" + error.Message, error); }
        catch (MissingSeedException error) { throw new FormatException("不支持随机抖动 H 字段，请填写明确的分钟或小时。", error); }
    }

    internal static DateTimeOffset[] Preview(string? expression, DateTimeOffset now)
    {
        var cron = Parse(expression);
        var result = new List<DateTimeOffset>(5);
        for (var cursor = now; result.Count < 5;)
        {
            if (cron.GetNextOccurrence(cursor, TimeZone) is not { } next) break;
            result.Add(next);
            cursor = next;
        }
        if (result.Count == 0) throw new FormatException("此 Cron 没有可执行时间，请检查日期与星期的组合。");
        return result.ToArray();
    }

    internal static void Validate(ChannelScheduleRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Id) || string.IsNullOrWhiteSpace(rule.Name) || rule.Name.Length > 120)
            throw new FormatException("规则名称不能为空，且不能超过 120 字。");
        _ = Parse(rule.Cron);
        if (rule.EnableChannelIds is null || rule.DisableChannelIds is null
            || rule.EnableChannelIds.Length + rule.DisableChannelIds.Length is < 1 or > 1000)
            throw new FormatException("每条规则请选择 1–1000 个渠道。");
        var ids = rule.EnableChannelIds.Concat(rule.DisableChannelIds).ToArray();
        if (ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Length)
            throw new FormatException("渠道不能重复，也不能同时出现在启用与禁用列表。");
        if (rule.ActiveFromUtc == default || rule.LastProcessedAtUtc < rule.ActiveFromUtc)
            throw new FormatException("定时规则的执行进度无效。");
    }

    internal static ChannelScheduleDue[] Due(IReadOnlyList<ChannelScheduleRule> rules, DateTimeOffset now)
    {
        // 直接反向寻找最近一次，长时间停机也不逐分钟/逐事件扫描。
        var due = new List<ChannelScheduleDue>();
        foreach (var rule in rules.Where(rule => rule.Enabled))
        {
            var at = Parse(rule.Cron).GetPreviousOccurrence(now, TimeZone, inclusive: true);
            if (at is null || at <= rule.ActiveFromUtc || at <= rule.LastProcessedAtUtc) continue;
            due.Add(new(rule, at.Value.ToUniversalTime(),
                [.. rule.EnableChannelIds.Select(id => new ChannelScheduleAction(id, true)),
                 .. rule.DisableChannelIds.Select(id => new ChannelScheduleAction(id, false))], null));
        }

        var latest = due.SelectMany(run => run.Actions.Select(action => (action.ChannelId, run.ScheduledAtUtc)))
            .GroupBy(item => item.ChannelId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Max(item => item.ScheduledAtUtc), StringComparer.OrdinalIgnoreCase);
        var current = due.Select(run => run with
        {
            Actions = run.Actions.Where(action => latest[action.ChannelId] == run.ScheduledAtUtc).ToArray()
        }).ToArray();
        var conflicts = current.SelectMany(run => run.Actions.Select(action => (Run: run, Action: action)))
            .GroupBy(item => item.Action.ChannelId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(item => item.Action.Enabled).Distinct().Count() > 1)
            .SelectMany(group => group.Select(item => item.Run.Rule.Id)).ToHashSet(StringComparer.Ordinal);
        return current.Select(run => conflicts.Contains(run.Rule.Id)
                ? run with { Error = "同一时刻有规则对同一渠道执行相反操作，本组已跳过。" } : run)
            .OrderBy(run => run.ScheduledAtUtc).ThenBy(run => run.Rule.Id, StringComparer.Ordinal).ToArray();
    }
}
