using System.Text.Json;
using System.Text.Json.Nodes;
using Router.Contracts.Domain;

namespace Plugins.UniversalForward;

public sealed partial class UniversalForwardTerminal
{
    private const string ChannelSwitchField = "channelScheduleSwitch";
    internal TimeProvider ScheduleTimeProvider { get; init; } = TimeProvider.System;
    private sealed record ChannelSwitchStamp(DateTimeOffset AtUtc, string Source, string? RuleId = null);
    private sealed record ChannelEnableChange(Account? Account, int StatusCode, string Status, string Message, bool MatchesTarget);

    private static ChannelSwitchStamp? ReadChannelSwitch(Dictionary<string, string?> fields)
    {
        if (!fields.TryGetValue(ChannelSwitchField, out var json)) return null;
        try
        {
            var stamp = JsonSerializer.Deserialize<ChannelSwitchStamp>(json ?? "", JsonOptions);
            if (stamp is null || stamp.AtUtc == default || stamp.Source is not ("manual" or "schedule"))
                throw new FormatException("渠道定时执行标记无效，请手动设置一次渠道开关后重试。");
            return stamp;
        }
        catch (JsonException error) { throw new FormatException("渠道定时执行标记无效，请手动设置一次渠道开关后重试。", error); }
    }

    private void WriteManualChannelSwitch(Dictionary<string, string?> fields)
    {
        var at = ScheduleTimeProvider.GetUtcNow();
        try
        {
            // 时钟回拨时仍覆盖先前的动作，但不能使旧定时点重新获得写入资格。
            if (ReadChannelSwitch(fields) is { } previous && previous.AtUtc > at) at = previous.AtUtc;
        }
        catch (FormatException) { /* 明确的人工开关可修复损坏的执行标记。 */ }
        fields[ChannelSwitchField] = JsonSerializer.Serialize(new ChannelSwitchStamp(at, "manual"), JsonOptions);
    }

    private async Task<ChannelEnableChange> ChangeChannelEnabledAsync(string id, bool enabled,
        CancellationToken cancellationToken, DateTimeOffset? scheduledAt = null, string? ruleId = null)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var existing = await _host.Accounts.GetAsync(id, cancellationToken);
            if (existing is null) return new(null, 404, "failed", "渠道不存在。", false);
            var credentialVersion = existing.CredentialVersion;
            if (!string.Equals(existing.Platform, ForwardApiPlatform, StringComparison.OrdinalIgnoreCase)
                || !TryReadSettings(existing, out var current) || existing.Credential is not CustomCredential custom)
                return new(existing, 400, "failed", "渠道配置无效。", false);
            var fields = new Dictionary<string, string?>(custom.Fields, StringComparer.Ordinal);
            if (scheduledAt is { } at)
            {
                ChannelSwitchStamp? previous;
                try { previous = ReadChannelSwitch(fields); }
                catch (FormatException error) { return new(existing, 409, "failed", error.Message, false); }
                if (previous is not null && previous.AtUtc >= at)
                    return new(existing, 200, "skipped", previous.Source == "manual"
                        ? "保留此定时点之后的手动开关。" : "此时刻已处理，或已有更新的定时动作。", current.Enabled == enabled);
                fields[ChannelSwitchField] = JsonSerializer.Serialize(new ChannelSwitchStamp(at, "schedule", ruleId), JsonOptions);
            }
            else WriteManualChannelSwitch(fields);

            if (JsonNode.Parse(fields["settings"]!) is not JsonObject settings)
                return new(existing, 400, "failed", "渠道配置无效。", false);
            foreach (var name in settings.Select(item => item.Key).Where(name => name.Equals("enabled", StringComparison.OrdinalIgnoreCase)).ToArray())
                settings.Remove(name);
            settings["enabled"] = enabled;
            fields["settings"] = settings.ToJsonString();
            // 状态与去重/人工标记一同提交；崩溃在进度文件保存之前也不会重复覆盖人工操作。
            var saved = await _host.Accounts.CompareExchangeCredentialAsync(existing.Id, credentialVersion,
                new CustomCredential(fields), cancellationToken);
            if (saved is not null) return new(saved, 200, "applied", enabled ? "已启用。" : "已禁用。", true);
        }
        return new(null, 409, "failed", "渠道配置同时被修改，请刷新后重试。", false);
    }
}
