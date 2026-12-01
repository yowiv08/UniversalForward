using System.Text.Json.Serialization;

namespace Plugins.UniversalForward;

internal sealed record ChannelScheduleDocument
{
    [JsonRequired] public int Version { get; init; } = 1;
    [JsonRequired] public ChannelScheduleRule[] Rules { get; init; } = [];
}

/// <summary>每次操作重读文件，热重载的候选版本不会捕获旧版本尚未完成的进度。</summary>
internal sealed class ChannelScheduleStore
{
    private readonly SettingsFile<ChannelScheduleDocument> _file;
    internal ChannelScheduleDocument Value => _file.Value;
    internal string? LoadError => _file.LoadError is null ? null
        : "定时配置读取失败，自动切换已暂停。请修复或恢复插件数据目录中的 channel-schedules.json 后刷新。";

    internal ChannelScheduleStore(string directory)
        => _file = new(Path.Combine(directory, "channel-schedules.json"), new(), Validate);

    internal Task SaveAsync(ChannelScheduleDocument document, CancellationToken cancellationToken)
        => _file.SaveAsync(document, cancellationToken);

    private static void Validate(ChannelScheduleDocument document)
    {
        if (document.Version != 1 || document.Rules is null || document.Rules.Length > 200
            || document.Rules.Any(rule => rule is null)
            || document.Rules.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != document.Rules.Length)
            throw new FormatException("定时配置格式无效，最多支持 200 条规则。");
        foreach (var rule in document.Rules) ChannelScheduleEngine.Validate(rule);
    }
}
