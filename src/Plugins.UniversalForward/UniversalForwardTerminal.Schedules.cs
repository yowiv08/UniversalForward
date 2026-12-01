using Router.Contracts.Domain;
using Router.Contracts.Host;
using Router.Contracts.Plugins;

namespace Plugins.UniversalForward;

public sealed partial class UniversalForwardTerminal
{
    private readonly SemaphoreSlim _schedulesGate = new(1, 1);
    private string? _scheduleRuntimeError;
    private DateTimeOffset? _lastScheduleCheck;
    private bool _scheduleSnapshotPending;

    [PluginEndpoint("GET", "schedules")]
    public Task<PluginResult> GetChannelSchedulesAsync(PluginHttpContext context)
        => WithScheduleStoreAsync(context, async store =>
        {
            var accounts = await _host.Accounts.ListAsync(ForwardApiPlatform, context.CancellationToken);
            return context.Ok(new
            {
                timeZone = "UTC+8", serverTimeUtc = ScheduleTimeProvider.GetUtcNow(), checkedAtUtc = _lastScheduleCheck,
                error = _scheduleRuntimeError,
                rules = store.Value.Rules.Select(rule => ScheduleView(rule, accounts)),
                channels = accounts.Select(account => new
                {
                    account.Id, label = account.Label ?? account.Id,
                    enabled = TryReadSettings(account, out var settings) && settings.Enabled
                })
            });
        });

    [PluginEndpoint("POST", "schedules/preview")]
    public Task<PluginResult> PreviewChannelScheduleAsync(PluginHttpContext context)
    {
        if (!TryReadBody<ScheduleSaveInput>(context.Body, out var input))
            return Task.FromResult(context.BadRequest("请填写 Cron 表达式。"));
        try
        {
            return Task.FromResult(context.Ok(new
            {
                timeZone = "UTC+8", nextRuns = ChannelScheduleEngine.Preview(input.Cron, ScheduleTimeProvider.GetUtcNow())
            }));
        }
        catch (FormatException error) { return Task.FromResult(context.BadRequest(error.Message)); }
    }

    [PluginEndpoint("POST", "schedules/save")]
    public Task<PluginResult> SaveChannelScheduleAsync(PluginHttpContext context)
    {
        if (!TryReadBody<ScheduleSaveInput>(context.Body, out var input))
            return Task.FromResult(context.BadRequest("定时规则内容无效。"));
        return WithScheduleStoreAsync(context, async store =>
        {
            var previous = string.IsNullOrWhiteSpace(input.Id) ? null
                : store.Value.Rules.FirstOrDefault(rule => rule.Id == input.Id)
                    ?? throw new KeyNotFoundException("定时规则不存在，请刷新后重试。");
            var now = ScheduleTimeProvider.GetUtcNow();
            _ = ChannelScheduleEngine.Preview(input.Cron, now);
            var rule = new ChannelScheduleRule
            {
                Id = previous?.Id ?? Guid.NewGuid().ToString("N"), Name = input.Name?.Trim() ?? "",
                Enabled = input.Enabled ?? previous?.Enabled ?? true,
                Cron = string.Join(' ', input.Cron!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
                EnableChannelIds = NormalizeScheduleIds(input.EnableChannelIds),
                DisableChannelIds = NormalizeScheduleIds(input.DisableChannelIds), ActiveFromUtc = now,
                LastRun = previous?.LastRun
            };
            ChannelScheduleEngine.Validate(rule);
            var accounts = await _host.Accounts.ListAsync(ForwardApiPlatform, context.CancellationToken);
            var catalog = accounts.ToDictionary(account => account.Id, StringComparer.OrdinalIgnoreCase);
            if (rule.EnableChannelIds.Concat(rule.DisableChannelIds).Any(id => !catalog.ContainsKey(id)))
                return context.BadRequest("规则包含已删除或不属于此插件的渠道，请重新选择。");
            rule = rule with
            {
                EnableChannelIds = rule.EnableChannelIds.Select(id => catalog[id].Id).ToArray(),
                DisableChannelIds = rule.DisableChannelIds.Select(id => catalog[id].Id).ToArray()
            };
            var rules = previous is null ? [.. store.Value.Rules, rule]
                : store.Value.Rules.Select(item => item.Id == rule.Id ? rule : item).ToArray();
            await store.SaveAsync(store.Value with { Rules = rules }, context.CancellationToken);
            return context.Ok(new { rule = ScheduleView(rule, accounts) });
        });
    }

    [PluginEndpoint("POST", "schedules/enabled")]
    public Task<PluginResult> SetChannelScheduleEnabledAsync(PluginHttpContext context)
    {
        if (!TryReadBody<ScheduleSaveInput>(context.Body, out var input)
            || string.IsNullOrWhiteSpace(input.Id) || input.Enabled is null)
            return Task.FromResult(context.BadRequest("请指定规则 ID 和启用状态。"));
        return WithScheduleStoreAsync(context, async store =>
        {
            var previous = store.Value.Rules.FirstOrDefault(rule => rule.Id == input.Id)
                ?? throw new KeyNotFoundException("定时规则不存在。");
            var rule = previous.Enabled == input.Enabled.Value ? previous
                : previous with { Enabled = input.Enabled.Value, ActiveFromUtc = ScheduleTimeProvider.GetUtcNow(), LastProcessedAtUtc = null };
            await store.SaveAsync(store.Value with
            {
                Rules = store.Value.Rules.Select(item => item.Id == rule.Id ? rule : item).ToArray()
            }, context.CancellationToken);
            var accounts = await _host.Accounts.ListAsync(ForwardApiPlatform, context.CancellationToken);
            return context.Ok(new { rule = ScheduleView(rule, accounts) });
        });
    }

    [PluginEndpoint("POST", "schedules/delete")]
    public Task<PluginResult> DeleteChannelScheduleAsync(PluginHttpContext context)
    {
        if (!TryReadBody<ScheduleSaveInput>(context.Body, out var input) || string.IsNullOrWhiteSpace(input.Id))
            return Task.FromResult(context.BadRequest("请指定规则 ID。"));
        return WithScheduleStoreAsync(context, async store =>
        {
            if (!store.Value.Rules.Any(rule => rule.Id == input.Id)) throw new KeyNotFoundException("定时规则不存在。");
            await store.SaveAsync(store.Value with { Rules = store.Value.Rules.Where(rule => rule.Id != input.Id).ToArray() }, context.CancellationToken);
            return context.Ok(new { deleted = true });
        });
    }

    private async Task<PluginResult> WithScheduleStoreAsync(PluginHttpContext context,
        Func<ChannelScheduleStore, Task<PluginResult>> action)
    {
        await _schedulesGate.WaitAsync(context.CancellationToken);
        try
        {
            var store = new ChannelScheduleStore(SettingsDirectory);
            if (store.LoadError is { } error) return context.Json(503, new { error });
            return await action(store);
        }
        catch (FormatException error) { return context.BadRequest(error.Message); }
        catch (KeyNotFoundException error) { return context.Json(404, new { error = error.Message }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return context.Json(503, new { error = "定时配置保存或读取失败，请检查插件数据目录权限。" }); }
        finally { _schedulesGate.Release(); }
    }

    private static string[] NormalizeScheduleIds(string[]? ids)
        => (ids ?? []).Select(id => id?.Trim() ?? "").ToArray();

    private static object ScheduleView(ChannelScheduleRule rule, IReadOnlyList<Account> accounts)
    {
        var ids = accounts.Select(account => account.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var after = rule.LastProcessedAtUtc is { } at && at > rule.ActiveFromUtc ? at : rule.ActiveFromUtc;
        return new
        {
            rule.Id, rule.Name, rule.Enabled, rule.Cron, rule.EnableChannelIds, rule.DisableChannelIds,
            rule.LastRun, rule.ActiveFromUtc,
            nextRunAtUtc = rule.Enabled ? ChannelScheduleEngine.Parse(rule.Cron).GetNextOccurrence(after, ChannelScheduleEngine.TimeZone)?.ToUniversalTime() : null,
            missingChannelIds = rule.EnableChannelIds.Concat(rule.DisableChannelIds).Where(id => !ids.Contains(id)).ToArray()
        };
    }

    internal async Task RunChannelSchedulesAsync(PluginScheduledTaskContext context)
    {
        await _schedulesGate.WaitAsync(context.CancellationToken);
        try
        {
            var now = ScheduleTimeProvider.GetUtcNow();
            _lastScheduleCheck = now;
            var store = new ChannelScheduleStore(SettingsDirectory);
            if (store.LoadError is { } error) throw new IOException(error);
            await RefreshScheduleSnapshotAsync(context.CancellationToken);
            var due = ChannelScheduleEngine.Due(store.Value.Rules, now);
            if (due.Length == 0) { _scheduleRuntimeError = null; return; }
            var accounts = await _host.Accounts.ListAsync(ForwardApiPlatform, context.CancellationToken);
            var ids = accounts.Select(account => account.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            due = due.Select(run => run.Rule.EnableChannelIds.Concat(run.Rule.DisableChannelIds).Any(id => !ids.Contains(id))
                ? run with { Error = "规则引用的渠道已删除，本组已跳过，请编辑规则。" } : run).ToArray();
            var runs = due.ToDictionary(run => run.Rule.Id, run => new ChannelScheduleRun(
                run.ScheduledAtUtc, now, null, "running", "正在执行。", []), StringComparer.Ordinal);
            // 在触碰渠道之前写入运行意图；磁盘不可写时不执行半套无进度的任务。
            await store.SaveAsync(store.Value with
            {
                Rules = store.Value.Rules.Select(rule => runs.TryGetValue(rule.Id, out var run) ? rule with { LastRun = run } : rule).ToArray()
            }, context.CancellationToken);
            var outcomes = due.ToDictionary(run => run.Rule.Id, _ => new List<ChannelScheduleActionResult>(), StringComparer.Ordinal);
            var blocked = due.Where(run => run.Error is not null).Select(run => run.Rule.Id).ToHashSet(StringComparer.Ordinal);
            try
            {
                // 所有启用动作先于禁用动作；每组启用失败仅阻止该组的禁用。
                foreach (var phase in new[] { true, false })
                foreach (var run in due)
                {
                    if (run.Error is not null) continue;
                    foreach (var action in run.Actions.Where(action => action.Enabled == phase))
                    {
                        context.CancellationToken.ThrowIfCancellationRequested();
                        if (!phase && blocked.Contains(run.Rule.Id))
                        {
                            outcomes[run.Rule.Id].Add(new(action.ChannelId, false, "skipped", "本组启用未完成，保留原渠道状态。"));
                            continue;
                        }
                        var result = await ApplyScheduleActionAsync(run, action, context.CancellationToken);
                        outcomes[run.Rule.Id].Add(new(action.ChannelId, action.Enabled, result.Status, result.Message));
                        if (phase && !result.MatchesTarget) blocked.Add(run.Rule.Id);
                    }
                }
                foreach (var run in due)
                {
                    var actions = outcomes[run.Rule.Id].ToArray();
                    var failed = run.Error is not null || blocked.Contains(run.Rule.Id) || actions.Any(action => action.Status == "failed");
                    var applied = actions.Any(action => action.Status == "applied");
                    var status = failed ? applied ? "partial" : "failed" : applied ? "completed" : "skipped";
                    var message = run.Error ?? (failed ? "部分动作未完成，请查看明细；下次 Cron 时刻再尝试。"
                        : run.Actions.Length == 0 ? "已由更新的定时点取代，无需重放。"
                        : applied ? "定时切换已完成。" : "已处理或保留较新的手动开关。");
                    runs[run.Rule.Id] = new(run.ScheduledAtUtc, now, ScheduleTimeProvider.GetUtcNow(), status, message, actions);
                }
                await store.SaveAsync(store.Value with
                {
                    Rules = store.Value.Rules.Select(rule => runs.TryGetValue(rule.Id, out var run)
                        ? rule with { LastProcessedAtUtc = run.ScheduledAtUtc, LastRun = run } : rule).ToArray()
                }, context.CancellationToken);
            }
            finally
            {
                // CAS 可能已落盘，即使取消也发布新路由；失败时下个回调先重建快照。
                using var refreshTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await RefreshScheduleSnapshotAsync(refreshTimeout.Token);
            }
            foreach (var run in due)
                await TryLogAsync("channel.schedule.completed", $"定时规则“{run.Rule.Name}”：{runs[run.Rule.Id].Message}",
                    runs[run.Rule.Id].Status is "failed" or "partial" ? "Warning" : "Information", taskName: "channel-schedules",
                    details: new { ruleId = run.Rule.Id, run.Rule.Cron, result = runs[run.Rule.Id] });
            _scheduleRuntimeError = null;
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            _scheduleRuntimeError = "定时检查未完成，请检查配置文件、数据目录权限或宿主账号服务；恢复后会补齐未完成的最新状态。";
            await TryLogAsync("channel.schedule.failed", _scheduleRuntimeError, "Error", taskName: "channel-schedules");
            throw;
        }
        finally { _schedulesGate.Release(); }
    }

    private async Task<ChannelEnableChange> ApplyScheduleActionAsync(ChannelScheduleDue run, ChannelScheduleAction action,
        CancellationToken cancellationToken)
    {
        try
        {
            _scheduleSnapshotPending = true;
            return await ChangeChannelEnabledAsync(action.ChannelId, action.Enabled, cancellationToken, run.ScheduledAtUtc, run.Rule.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            return new(null, 503, "failed", $"渠道状态保存失败（{error.GetType().Name}），请检查宿主账号服务。", false);
        }
    }

    private async Task RefreshScheduleSnapshotAsync(CancellationToken cancellationToken)
    {
        if (!_scheduleSnapshotPending) return;
        await RebuildAccountModelSnapshotAsync(_host.PluginKey, cancellationToken);
        _host.Models.Invalidate(ForwardApiPlatform);
        _scheduleSnapshotPending = false;
    }

    private sealed class ScheduleSaveInput
    {
        public ScheduleSaveInput() { }
        public string? Id { get; init; }
        public string? Name { get; init; }
        public bool? Enabled { get; init; }
        public string? Cron { get; init; }
        public string[]? EnableChannelIds { get; init; }
        public string[]? DisableChannelIds { get; init; }
    }
}
