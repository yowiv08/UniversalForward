using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moq;
using Plugins.UniversalForward;
using Router.Contracts.Domain;
using Router.Contracts.Host;
using Router.Contracts.Plugins;

namespace UniversalForward.Tests;

[TestClass]
public sealed class UniversalForwardScheduledTaskTests
{
    private static readonly string[] ChannelA = ["a"];
    private static readonly string[] UppercaseChannelA = ["A"];
    private static readonly string[] MissingChannel = ["missing"];
    private static readonly string[] MorningWrites = ["a:True", "b:False"];
    private static readonly string[] FullDayWrites = ["a:True", "b:False", "b:True", "a:False"];
    private static readonly string[] NoonWrites = ["b:True", "a:False"];
    private static readonly string[] IndependentWrites = ["c:True"];
    [TestMethod]
    public void RegistersOnlyOneMinuteChannelScheduleAndRequiresAdmin()
    {
        using var terminal = new UniversalForwardTerminal(PluginTestHost.Create("universalforward"));
        var builder = new Mock<IPluginBuilder>();
        var tasks = new List<ScheduledTaskRegistration>();
        builder.Setup(value => value.ScheduledTask(It.IsAny<ScheduledTaskRegistration>()))
            .Callback((ScheduledTaskRegistration task) => tasks.Add(task));
        terminal.Configure(builder.Object);
        Assert.HasCount(1, tasks);
        Assert.AreEqual("channel-schedules", tasks[0].Name);
        Assert.AreEqual("* * * * *", tasks[0].Cron);
        foreach (var method in typeof(UniversalForwardTerminal).GetMethods())
        {
            if (Attribute.GetCustomAttribute(method, typeof(PluginEndpointAttribute)) is PluginEndpointAttribute attribute
                && attribute.Path.StartsWith("schedules", StringComparison.Ordinal))
                Assert.AreEqual(PluginAuthPolicy.AdminSession, attribute.Auth);
        }
    }

    [TestMethod]
    [DataRow("0 8 * * *", "2026-12-01T08:00:00+08:00")]
    [DataRow("*/15 8-10 * * 1-5", "2026-12-01T08:00:00+08:00")]
    [DataRow("0 0 L * *", "2026-12-31T00:00:00+08:00")]
    [DataRow("0 9 * * MON#2", "2026-12-14T09:00:00+08:00")]
    [DataRow("0 9 1W * *", "2026-12-01T09:00:00+08:00")]
    public async Task PreviewsFiveOccurrencesInUtcEight(string cron, string expected)
    {
        using var test = new ScheduleFixture();
        var result = await test.Terminal.PreviewChannelScheduleAsync(Context(new { cron }));
        Assert.AreEqual(200, result.StatusCode);
        var times = Body(result).GetProperty("nextRuns").EnumerateArray().Select(value => value.GetDateTimeOffset()).ToArray();
        Assert.HasCount(5, times);
        Assert.AreEqual(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), times[0]);
        Assert.IsTrue(times.All(time => time.Offset == TimeSpan.FromHours(8)));
        Assert.IsFalse(Directory.Exists(test.DirectoryPath), "Preview must not create files.");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("* * * * * *")]
    [DataRow("0 0 8 * * * 2026")]
    [DataRow("@daily")]
    [DataRow("H * * * *")]
    [DataRow("61 8 * * *")]
    [DataRow("0 0 31 2 *")]
    public async Task InvalidOrNonFiveFieldCronDoesNotWrite(string cron)
    {
        using var test = new ScheduleFixture();
        Assert.AreEqual(400, (await test.Terminal.PreviewChannelScheduleAsync(Context(new { cron }))).StatusCode);
        Assert.AreEqual(400, (await test.Terminal.SaveChannelScheduleAsync(Context(new { name = "Invalid", cron, enableChannelIds = ChannelA }))).StatusCode);
        Assert.IsFalse(Directory.Exists(test.DirectoryPath));
    }

    [TestMethod]
    public async Task EightAndTwelveSwitchesPublishModelsAndPreserveOtherSettings()
    {
        using var test = new ScheduleFixture();
        await test.AddDailyPair();
        var original = ChannelKeysTests.Settings(test.Accounts["a"]);
        test.Accounts["a"].Status = new ResourceStatus { State = ResourceState.Active, CooldownUntil = test.Clock.GetUtcNow().AddHours(1) };
        var status = test.Accounts["a"].Status;
        await test.Tick("2026-12-01T07:59:59+08:00");
        Assert.IsEmpty(test.Writes);
        await test.Tick("2026-12-01T08:00:00+08:00");
        CollectionAssert.AreEqual(MorningWrites, test.Writes);
        Assert.IsTrue(test.Enabled("a")); Assert.IsFalse(test.Enabled("b"));
        Assert.AreSame(status, test.Accounts["a"].Status);
        var updated = ChannelKeysTests.Settings(test.Accounts["a"]);
        original.Remove("enabled"); updated.Remove("enabled");
        Assert.IsTrue(JsonNode.DeepEquals(original, updated));
        var models = await test.Terminal.GetModelsAsync(new ModelQueryContext(), CancellationToken.None);
        Assert.HasCount(1, models);
        StringAssert.Contains(JsonSerializer.Serialize(models), "model-a");
        await test.Tick("2026-12-01T12:00:01+08:00");
        CollectionAssert.AreEqual(FullDayWrites, test.Writes);
        models = await test.Terminal.GetModelsAsync(new ModelQueryContext(), CancellationToken.None);
        Assert.HasCount(1, models);
        StringAssert.Contains(JsonSerializer.Serialize(models), "model-b");
        Mock.Get(test.Host.Services.Models).Verify(service => service.Invalidate("universalforward"), Times.Exactly(2));
    }

    [TestMethod]
    public async Task RestartCoalescesMissedDaysAndDoesNotReplayCompletedOrRolledBackTimes()
    {
        using var test = new ScheduleFixture();
        await test.AddDailyPair();
        test.Restart();
        await test.Tick("2026-12-05T13:00:00+08:00");
        CollectionAssert.AreEqual(NoonWrites, test.Writes);
        test.Restart();
        await test.Tick("2026-12-05T13:00:30+08:00");
        await test.Tick("2026-12-05T07:00:00+08:00");
        Assert.HasCount(2, test.Writes);
        await test.Tick("2026-12-06T08:00:00+08:00");
        Assert.IsTrue(test.Enabled("a")); Assert.IsFalse(test.Enabled("b"));
        Assert.HasCount(4, test.Writes);
    }

    [TestMethod]
    public async Task ManualOverrideSurvivesRestartUntilNextRelatedOccurrence()
    {
        using var test = new ScheduleFixture();
        await test.AddDailyPair();
        await test.Tick("2026-12-01T08:00:00+08:00");
        test.Clock.Set("2026-12-01T09:00:00+08:00");
        await test.Manual("a", false);
        test.Restart();
        await test.Tick("2026-12-01T10:00:00+08:00");
        Assert.IsFalse(test.Enabled("a")); Assert.HasCount(3, test.Writes);
        await test.Tick("2026-12-01T12:00:00+08:00");
        await test.Tick("2026-12-02T08:00:00+08:00");
        Assert.IsTrue(test.Enabled("a")); Assert.IsFalse(test.Enabled("b"));
    }

    [TestMethod]
    public async Task NewerManualChangeAlsoBeatsUnprocessedMissedOccurrence()
    {
        using var test = new ScheduleFixture();
        await test.AddRule("morning", "0 8 * * *", ["a"], ["b"]);
        test.Clock.Set("2026-12-01T09:00:00+08:00");
        await test.Manual("a", false);
        test.Writes.Clear(); test.Restart();
        await test.Tick("2026-12-01T10:00:00+08:00");
        Assert.IsEmpty(test.Writes);
        Assert.IsTrue(test.Enabled("b"), "A manually disabled replacement must not cause the original to be disabled.");
        await test.Tick("2026-12-02T08:00:00+08:00");
        Assert.IsTrue(test.Enabled("a")); Assert.IsFalse(test.Enabled("b"));
    }

    [TestMethod]
    public async Task ChannelEditorEnabledChangesAreManualButOrdinaryEditsAreNot()
    {
        using var test = new ScheduleFixture();
        await test.AddRule("morning", "0 8 * * *", ["a"], []);
        test.Clock.Set("2026-12-01T09:00:00+08:00");
        Assert.AreEqual(200, (await test.Terminal.SaveAccountAsync(Context(new { id = "a", label = "a", weight = 42 }))).StatusCode);
        await test.Tick("2026-12-01T10:00:00+08:00");
        Assert.IsTrue(test.Enabled("a"), "Editing weight does not mask missed schedules.");
        test.Clock.Set("2026-12-01T10:30:00+08:00");
        Assert.AreEqual(200, (await test.Terminal.SaveAccountAsync(Context(new { id = "a", label = "a", enabled = false }))).StatusCode);
        test.Restart();
        await test.Tick("2026-12-01T11:00:00+08:00");
        Assert.IsFalse(test.Enabled("a"));
    }

    [TestMethod]
    public async Task PauseResumeAndEditsStartAfterSaveWithoutBackfillingPausedTime()
    {
        using var test = new ScheduleFixture();
        var id = await test.AddRule("morning", "0 8 * * *", ["a"], []);
        Assert.AreEqual(200, (await test.Terminal.SetChannelScheduleEnabledAsync(Context(new { id, enabled = false }))).StatusCode);
        await test.Tick("2026-12-01T09:00:00+08:00");
        Assert.IsEmpty(test.Writes);
        Assert.AreEqual(200, (await test.Terminal.SetChannelScheduleEnabledAsync(Context(new { id, enabled = true }))).StatusCode);
        await test.Tick("2026-12-01T10:00:00+08:00");
        Assert.IsEmpty(test.Writes);
        Assert.AreEqual(200, (await test.Terminal.SaveChannelScheduleAsync(Context(new
        { id, name = "changed", cron = "0 9 * * *", enableChannelIds = ChannelA }))).StatusCode);
        await test.Tick("2026-12-01T11:00:00+08:00");
        Assert.IsEmpty(test.Writes);
        await test.Tick("2026-12-02T09:00:00+08:00");
        Assert.IsTrue(test.Enabled("a"));
        Assert.AreEqual(200, (await test.Terminal.DeleteChannelScheduleAsync(Context(new { id }))).StatusCode);
        await test.Tick("2026-12-03T09:00:00+08:00");
        Assert.HasCount(1, test.Writes);
    }

    [TestMethod]
    public async Task SameInstantConflictsSkipWholeGroupsButOtherRulesContinue()
    {
        using var test = new ScheduleFixture();
        test.AddAccount("c", false);
        await test.AddRule("first", "0 8 * * *", ["a"], ["b"]);
        await test.AddRule("conflict", "0 8 * * 1-5", [], ["a"]);
        await test.AddRule("independent", "0 8 * * *", ["c"], []);
        await test.Tick("2026-12-01T08:00:00+08:00");
        CollectionAssert.AreEqual(IndependentWrites, test.Writes);
        var rules = Body(await test.Terminal.GetChannelSchedulesAsync(Context())).GetProperty("rules").EnumerateArray().ToArray();
        Assert.AreEqual(2, rules.Count(rule => rule.GetProperty("lastRun").GetProperty("status").GetString() == "failed"));
    }

    [TestMethod]
    public async Task DeletedChannelBlocksWholeRuleAndSaveRejectsMissingOrContradictoryTargets()
    {
        using var test = new ScheduleFixture();
        Assert.AreEqual(400, (await test.Terminal.SaveChannelScheduleAsync(Context(new
        { name = "bad", cron = "0 8 * * *", enableChannelIds = ChannelA, disableChannelIds = UppercaseChannelA }))).StatusCode);
        Assert.AreEqual(400, (await test.Terminal.SaveChannelScheduleAsync(Context(new
        { name = "missing", cron = "0 8 * * *", enableChannelIds = MissingChannel }))).StatusCode);
        await test.AddRule("morning", "0 8 * * *", ["a"], ["b"]);
        test.Accounts.Remove("a");
        await test.Tick("2026-12-01T08:00:00+08:00");
        Assert.IsEmpty(test.Writes); Assert.IsTrue(test.Enabled("b"));
        var rule = Body(await test.Terminal.GetChannelSchedulesAsync(Context())).GetProperty("rules")[0];
        Assert.AreEqual("a", rule.GetProperty("missingChannelIds")[0].GetString());
        Assert.AreEqual("failed", rule.GetProperty("lastRun").GetProperty("status").GetString());
    }

    [TestMethod]
    public async Task FailedEnableKeepsOriginalAndRetriesOnlyAtNextCronPoint()
    {
        using var test = new ScheduleFixture();
        test.AddAccount("c", false);
        await test.AddRule("morning", "0 8 * * *", ["c", "a"], ["b"]);
        test.RejectCas.Add("a");
        await test.Tick("2026-12-01T08:00:00+08:00");
        Assert.IsTrue(test.Enabled("c")); Assert.IsTrue(test.Enabled("b")); Assert.IsFalse(test.Enabled("a"));
        var rule = Body(await test.Terminal.GetChannelSchedulesAsync(Context())).GetProperty("rules")[0];
        Assert.AreEqual("partial", rule.GetProperty("lastRun").GetProperty("status").GetString());
        test.RejectCas.Clear();
        await test.Tick("2026-12-01T08:01:00+08:00");
        Assert.IsFalse(test.Enabled("a"));
        await test.Tick("2026-12-02T08:00:00+08:00");
        Assert.IsTrue(test.Enabled("a")); Assert.IsFalse(test.Enabled("b"));
    }

    [TestMethod]
    public async Task CasConflictReadsFreshCredentialWithoutErasingConcurrentKeyEdit()
    {
        using var test = new ScheduleFixture();
        await test.AddRule("morning", "0 8 * * *", ["a"], []);
        test.BeforeCas = () =>
        {
            var account = test.Accounts["a"];
            var fields = new Dictionary<string, string?>(((CustomCredential)account.Credential).Fields);
            var settings = JsonNode.Parse(fields["settings"]!)!.AsObject();
            settings["apiKey"] = "new-concurrent-key"; fields["settings"] = settings.ToJsonString();
            account.Credential = new CustomCredential(fields); account.CredentialVersion++;
        };
        await test.Tick("2026-12-01T08:00:00+08:00");
        Assert.IsTrue(test.Enabled("a"));
        Assert.AreEqual("new-concurrent-key", ChannelKeysTests.Settings(test.Accounts["a"])["apiKey"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task LostProgressAfterAccountCommitDoesNotOverwriteNewerManualState()
    {
        using var test = new ScheduleFixture();
        await test.AddRule("morning", "0 8 * * *", ["a"], []);
        var before = await File.ReadAllTextAsync(test.StorePath);
        await test.Tick("2026-12-01T08:00:00+08:00");
        // 模拟账号 CAS 已提交、进度文件尚未替换时进程退出。
        await File.WriteAllTextAsync(test.StorePath, before);
        test.Clock.Set("2026-12-01T09:00:00+08:00");
        await test.Manual("a", false);
        test.Writes.Clear(); test.Restart();
        await test.Tick("2026-12-01T10:00:00+08:00");
        Assert.IsEmpty(test.Writes); Assert.IsFalse(test.Enabled("a"));
    }

    [TestMethod]
    public async Task CorruptStoragePausesAutomationButManualSwitchStillWorks()
    {
        using var test = new ScheduleFixture();
        await test.AddRule("morning", "0 8 * * *", ["a"], []);
        var valid = await File.ReadAllTextAsync(test.StorePath);
        await File.WriteAllTextAsync(test.StorePath, "not json");
        Assert.AreEqual(503, (await test.Terminal.GetChannelSchedulesAsync(Context())).StatusCode);
        await Assert.ThrowsAsync<IOException>(() => test.Tick("2026-12-01T08:00:00+08:00"));
        Assert.IsEmpty(test.Writes);
        await test.Manual("b", false);
        await File.WriteAllTextAsync(test.StorePath, valid);
        await test.Tick("2026-12-01T08:01:00+08:00");
        Assert.IsTrue(test.Enabled("a"));
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"version\":1}")]
    [DataRow("{\"version\":2,\"rules\":[]}")]
    [DataRow("{\"version\":1,\"rules\":null}")]
    public async Task StructurallyInvalidStoreIsNotSilentlyReplaced(string json)
    {
        using var test = new ScheduleFixture();
        Directory.CreateDirectory(test.DirectoryPath);
        await File.WriteAllTextAsync(test.StorePath, json);
        Assert.AreEqual(503, (await test.Terminal.GetChannelSchedulesAsync(Context())).StatusCode);
        Assert.AreEqual(503, (await test.Terminal.SaveChannelScheduleAsync(Context(new
        { name = "new", cron = "0 8 * * *", enableChannelIds = ChannelA }))).StatusCode);
        Assert.AreEqual(json, await File.ReadAllTextAsync(test.StorePath));
        Assert.IsEmpty(test.Writes);
    }

    [TestMethod]
    public async Task FailedProgressSaveRecoversWithoutDuplicateChannelWrites()
    {
        using var test = new ScheduleFixture();
        await test.AddRule("morning", "0 8 * * *", ["a"], []);
        var saved = await File.ReadAllTextAsync(test.StorePath);
        test.AfterWrite = () => { File.Delete(test.StorePath); Directory.CreateDirectory(test.StorePath); };
        var error = await Assert.ThrowsAsync<Exception>(() => test.Tick("2026-12-01T08:00:00+08:00"));
        Assert.IsTrue(error is IOException or UnauthorizedAccessException, "File replacement errors differ between Windows and Linux.");
        Assert.IsTrue(test.Enabled("a"));
        Directory.Delete(test.StorePath);
        await File.WriteAllTextAsync(test.StorePath, saved);
        test.Restart();
        await test.Tick("2026-12-01T08:01:00+08:00");
        Assert.HasCount(1, test.Writes);
        Assert.AreEqual("skipped", Body(await test.Terminal.GetChannelSchedulesAsync(Context()))
            .GetProperty("rules")[0].GetProperty("lastRun").GetProperty("status").GetString());
    }

    [TestMethod]
    public async Task CancelledInvocationDoesNotConsumeFutureWork()
    {
        using var test = new ScheduleFixture();
        await test.AddRule("morning", "0 8 * * *", ["a"], []);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => test.Terminal.RunChannelSchedulesAsync(new("universalforward", "universalforward", cancellation.Token)));
        Assert.IsEmpty(test.Writes);
        await test.Tick("2026-12-01T08:00:00+08:00");
        Assert.IsTrue(test.Enabled("a"));
    }

    [TestMethod]
    public async Task ManualChangeDuringScheduleCasWinsOnRetry()
    {
        using var test = new ScheduleFixture();
        await test.AddRule("morning", "0 8 * * *", ["a"], ["b"]);
        test.BeforeCas = () => test.Manual("a", false).GetAwaiter().GetResult();
        await test.Tick("2026-12-01T08:00:01+08:00");
        Assert.HasCount(1, test.Writes);
        Assert.IsFalse(test.Enabled("a")); Assert.IsTrue(test.Enabled("b"));
    }

    [TestMethod]
    public async Task ScheduleDoesNotReviveDisabledKeysOrHostAccountState()
    {
        using var test = new ScheduleFixture();
        var account = test.Accounts["a"];
        var fields = new Dictionary<string, string?>(((CustomCredential)account.Credential).Fields);
        fields["settings"] = """{"baseUrl":"https://upstream.example","enabled":false,"keys":[{"id":"off","name":"off","secret":"test-only","enabled":false}]}""";
        account.Credential = new CustomCredential(fields);
        account.Status = new ResourceStatus { State = ResourceState.Disabled };
        await test.AddRule("morning", "0 8 * * *", ["a"], []);
        await test.Tick("2026-12-01T08:00:00+08:00");
        Assert.IsTrue(test.Enabled("a"));
        Assert.AreEqual(ResourceState.Disabled, account.Status.State);
        Assert.IsFalse(ChannelKeysTests.Settings(account)["keys"]![0]!["enabled"]!.GetValue<bool>());
        var models = await test.Terminal.GetModelsAsync(new ModelQueryContext(), CancellationToken.None);
        Assert.HasCount(1, models);
        StringAssert.Contains(JsonSerializer.Serialize(models), "model-b");
    }

    [TestMethod]
    public void SimultaneousDayAndWeekdayFiltersUseAndSemantics()
    {
        var at = DateTimeOffset.Parse("2026-12-01T10:00:00+08:00", CultureInfo.InvariantCulture);
        var next = ChannelScheduleEngine.Preview("0 8 1 * MON", at)[0];
        Assert.AreEqual(1, next.Day);
        Assert.AreEqual(DayOfWeek.Monday, next.DayOfWeek);
        Assert.AreEqual(2027, next.Year);
        Assert.AreEqual(2, next.Month);
    }

    private static PluginHttpContext Context(object? body = null) => new()
    {
        PluginKey = "universalforward", Platform = "universalforward", Body = JsonSerializer.SerializeToElement(body ?? new { })
    };
    private static JsonElement Body(PluginResult result) => JsonSerializer.SerializeToElement(result.Body, JsonSerializerOptions.Web);

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.Parse("2026-12-01T07:50:00+08:00", CultureInfo.InvariantCulture);
        public override DateTimeOffset GetUtcNow() => _now.ToUniversalTime();
        internal void Set(string value) => _now = DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
    }

    private sealed class ScheduleFixture : IDisposable
    {
        internal string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "universalforward-schedule-tests", Guid.NewGuid().ToString("N"));
        internal string StorePath => Path.Combine(DirectoryPath, "channel-schedules.json");
        internal IPluginHost Host { get; } = PluginTestHost.Create("universalforward");
        internal ManualTime Clock { get; } = new();
        internal Dictionary<string, Account> Accounts { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> RejectCas { get; } = new(StringComparer.Ordinal);
        internal List<string> Writes { get; } = [];
        internal Action? BeforeCas { get; set; }
        internal Action? AfterWrite { get; set; }
        internal UniversalForwardTerminal Terminal { get; private set; }

        internal ScheduleFixture()
        {
            AddAccount("a", false); AddAccount("b", true);
            var accounts = Mock.Get(Host.Services.Accounts);
            accounts.Setup(value => value.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string id, CancellationToken _) => Accounts.TryGetValue(id, out var account) ? Copy(account) : null);
            accounts.Setup(value => value.ListAsync("universalforward", It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Accounts.Values.Select(Copy).ToArray());
            accounts.Setup(value => value.CompareExchangeCredentialAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<Credential>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string id, long version, Credential credential, CancellationToken cancellationToken) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var before = BeforeCas; BeforeCas = null; before?.Invoke();
                    if (!Accounts.TryGetValue(id, out var account) || account.CredentialVersion != version || RejectCas.Contains(id)) return null;
                    account.Credential = credential; account.CredentialVersion++;
                    Writes.Add(id + ":" + Enabled(id));
                    var after = AfterWrite; AfterWrite = null; after?.Invoke();
                    return Copy(account);
                });
            Terminal = CreateTerminal();
        }

        internal void AddAccount(string id, bool enabled) => Accounts[id] = new()
        {
            Id = id, Label = id, PluginKey = "universalforward", Platform = "universalforward", CredentialVersion = 1,
            Credential = new CustomCredential(new Dictionary<string, string?>
            {
                ["settings"] = JsonSerializer.Serialize(new { baseUrl = "https://upstream.example", apiKey = "test-only", enabled, future = new { preserve = true } }),
                ["models"] = JsonSerializer.Serialize(new[] { "model-" + id }), ["modelsConfigured"] = "true"
            })
        };
        internal bool Enabled(string id) => ChannelKeysTests.Settings(Accounts[id])["enabled"]!.GetValue<bool>();
        internal async Task<string> AddRule(string name, string cron, string[] enable, string[] disable)
        {
            var result = await Terminal.SaveChannelScheduleAsync(Context(new { name, cron, enableChannelIds = enable, disableChannelIds = disable }));
            Assert.AreEqual(200, result.StatusCode, Body(result).ToString());
            return Body(result).GetProperty("rule").GetProperty("id").GetString()!;
        }
        internal async Task AddDailyPair()
        {
            await AddRule("morning", "0 8 * * *", ["a"], ["b"]);
            await AddRule("noon", "0 12 * * *", ["b"], ["a"]);
        }
        internal Task Tick(string time)
        {
            Clock.Set(time);
            return Terminal.RunChannelSchedulesAsync(new("universalforward", "universalforward", CancellationToken.None));
        }
        internal async Task Manual(string id, bool enabled)
            => Assert.AreEqual(200, (await Terminal.SetAccountEnabledAsync(Context(new { id, enabled }))).StatusCode);
        internal void Restart() { Terminal.Dispose(); Terminal = CreateTerminal(); }
        private UniversalForwardTerminal CreateTerminal() => new(Host) { SettingsDirectory = DirectoryPath, ScheduleTimeProvider = Clock };
        private static Account Copy(Account account) => new()
        {
            Id = account.Id, Label = account.Label, PluginKey = account.PluginKey, Platform = account.Platform,
            Credential = account.Credential, CredentialVersion = account.CredentialVersion, Status = account.Status
        };
        public void Dispose()
        {
            Terminal.Dispose();
            if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, true);
        }
    }
}
