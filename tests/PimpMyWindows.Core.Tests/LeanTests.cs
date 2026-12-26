using PimpMyWindows.Core.Components;
using PimpMyWindows.Core.Diagnostics;
using PimpMyWindows.Core.Lean;
using PimpMyWindows.Core.Safety;

namespace PimpMyWindows.Core.Tests;

public class LeanTests
{
    private static ServiceEntry Svc(
        string name,
        ServiceStartMode mode = ServiceStartMode.Auto,
        bool running = true,
        long? memory = 50_000_000,
        string? exe = null,
        params string[] dependsOn) =>
        new(name, name + " (nome amigável)", mode, false, running, running ? 100 : 0, exe, memory, dependsOn);

    private static LeanRule Rule(string name, PlannedStart start = PlannedStart.Disabled, bool fallback = true, LeanCondition condition = LeanCondition.None) =>
        new(name, name, "porque sim", LeanLevel.Extreme, start, fallback, condition);

    // ---------- Inventário ----------

    private sealed class Q : ISystemQuery
    {
        public List<Dictionary<string, object?>> Services { get; } = [];

        public List<Dictionary<string, object?>> Links { get; } = [];

        public List<Dictionary<string, object?>> Processes { get; } = [];

        public bool FailDependencies { get; set; }

        public IReadOnlyList<IReadOnlyDictionary<string, object?>> Query(string scope, string wql)
        {
            if (wql.Contains("Win32_DependentService"))
            {
                return FailDependencies ? throw new InvalidOperationException("x") : Links;
            }

            return wql.Contains("Win32_Process") ? Processes : Services;
        }
    }

    private static Dictionary<string, object?> Row(params (string, object?)[] values) =>
        values.ToDictionary(v => v.Item1, v => v.Item2, StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, object?> Link(string needed, string needer) =>
        Row(("Antecedent", $"\\\\PC\\root\\cimv2:Win32_Service.Name=\"{needed}\""), ("Dependent", $"\\\\PC\\root\\cimv2:Win32_Service.Name=\"{needer}\""));

    [Fact]
    public void Inventory_ReadsModeDependenciesAndMemory()
    {
        var q = new Q();
        q.Services.Add(Row(("Name", "A"), ("DisplayName", "Servico A"), ("StartMode", "Auto"), ("State", "Running"), ("ProcessId", 10), ("PathName", "\"C:\\Programas\\a.exe\" -x")));
        q.Services.Add(Row(("Name", "B"), ("DisplayName", "B"), ("StartMode", "Manual"), ("State", "Stopped"), ("ProcessId", 0), ("PathName", "C:\\Windows\\system32\\svchost.exe -k x")));
        q.Services.Add(Row(("Name", "S1"), ("StartMode", "Auto"), ("State", "Running"), ("ProcessId", 20)));
        q.Services.Add(Row(("Name", "S2"), ("StartMode", "Auto"), ("State", "Running"), ("ProcessId", 20)));
        q.Links.Add(Link("A", "B"));
        q.Processes.Add(Row(("ProcessId", 10), ("WorkingSetSize", 12345L)));
        q.Processes.Add(Row(("ProcessId", 20), ("WorkingSetSize", 99999L)));

        var inventory = new ServiceInventoryService(q).Read();

        var a = inventory.Single(s => s.Name == "A");
        Assert.Equal(ServiceStartMode.Auto, a.StartMode);
        Assert.Equal(12345, a.MemoryBytes);
        Assert.Equal(@"C:\Programas\a.exe", a.ExecutablePath);
        Assert.Equal(new[] { "A" }, inventory.Single(s => s.Name == "B").DependsOn.ToArray());
        // S1 e S2 dividem o processo 20: a memória não pode ser atribuída a nenhum dos dois.
        Assert.Null(inventory.Single(s => s.Name == "S1").MemoryBytes);
    }

    [Fact]
    public void Inventory_UnknownDependents_AppearAsDriversThatBlock()
    {
        var q = new Q();
        q.Services.Add(Row(("Name", "A"), ("StartMode", "Auto"), ("State", "Running")));
        q.Links.Add(Link("A", "MeuDriver"));

        var inventory = new ServiceInventoryService(q).Read();
        var driver = inventory.Single(s => s.Name == "MeuDriver");
        Assert.Equal(ServiceStartMode.Unknown, driver.StartMode);

        var decision = DependencyValidator.Validate(inventory, [new("A", PlannedStart.Disabled, false)]).Single();
        Assert.Equal(PlanVerdict.Blocked, decision.Verdict);
    }

    [Fact]
    public void Inventory_WorksWithoutDependencyData()
    {
        var q = new Q { FailDependencies = true };
        q.Services.Add(Row(("Name", "A"), ("StartMode", "Auto"), ("State", "Running")));
        Assert.Single(new ServiceInventoryService(q).Read());
    }

    [Theory]
    [InlineData("\\\\PC\\root\\cimv2:Win32_Service.Name=\"Dnscache\"", "Dnscache")]
    [InlineData("\\\\.\\root\\cimv2:Win32_BaseService.Name=\"X-y_1\"", "X-y_1")]
    [InlineData("lixo", null)]
    public void NameOf_ParsesReferences(string reference, string? expected) =>
        Assert.Equal(expected, ServiceInventoryService.NameOf(reference));

    [Theory]
    [InlineData("\"C:\\Program Files\\App\\a.exe\" /svc", @"C:\Program Files\App\a.exe")]
    [InlineData(@"C:\Windows\system32\svchost.exe -k netsvcs", @"C:\Windows\system32\svchost.exe")]
    [InlineData("", null)]
    public void ExecutableOf_HandlesQuotes(string raw, string? expected) =>
        Assert.Equal(expected, ServiceInventoryService.ExecutableOf(raw));

    // ---------- Dependências ----------

    [Fact]
    public void Manual_IsAlwaysSafe_EvenWithDependents()
    {
        var inventory = new[] { Svc("Base"), Svc("Topo", dependsOn: "Base") };
        var decision = DependencyValidator.Validate(inventory, [new("Base", PlannedStart.Manual, false)]).Single();
        Assert.Equal(PlanVerdict.Apply, decision.Verdict);
        Assert.Equal(PlannedStart.Manual, decision.Effective);
    }

    [Fact]
    public void Disable_IsBlocked_WhenSomethingActiveDependsOnIt()
    {
        var inventory = new[] { Svc("Base"), Svc("Topo", dependsOn: "Base") };
        var decision = DependencyValidator.Validate(inventory, [new("Base", PlannedStart.Disabled, false)]).Single();
        Assert.Equal(PlanVerdict.Blocked, decision.Verdict);
        Assert.Contains("Topo", decision.Reason);
    }

    [Fact]
    public void Disable_FallsBackToManual_WhenAllowed()
    {
        var inventory = new[] { Svc("Base"), Svc("Topo", dependsOn: "Base") };
        var decision = DependencyValidator.Validate(inventory, [new("Base", PlannedStart.Disabled, true)]).Single();
        Assert.Equal(PlanVerdict.DowngradedToManual, decision.Verdict);
        Assert.Equal(PlannedStart.Manual, decision.Effective);
    }

    [Fact]
    public void Disable_PassesWhenDependentsAreDisabledTogetherOrAlready()
    {
        var inventory = new[]
        {
            Svc("Base"),
            Svc("Topo", dependsOn: "Base"),
            Svc("Antigo", ServiceStartMode.Disabled, dependsOn: "Base"),
        };
        var decisions = DependencyValidator.Validate(inventory, [new("Base", PlannedStart.Disabled, false), new("Topo", PlannedStart.Disabled, false)]);
        Assert.All(decisions, d => Assert.Equal(PlanVerdict.Apply, d.Verdict));
    }

    [Fact]
    public void Disable_ChainBlocksEverythingUpstream()
    {
        // C depende de B, que depende de A. Só A e B são pedidos: C continua ativo, então B é barrado e, em cadeia, A também.
        var inventory = new[] { Svc("A"), Svc("B", dependsOn: "A"), Svc("C", dependsOn: "B") };
        var decisions = DependencyValidator.Validate(inventory, [new("A", PlannedStart.Disabled, false), new("B", PlannedStart.Disabled, false)]);
        Assert.All(decisions, d => Assert.Equal(PlanVerdict.Blocked, d.Verdict));
    }

    [Fact]
    public void Protected_Missing_AndAlreadyDone_AreHandled()
    {
        var inventory = new[] { Svc("Dnscache"), Svc("Quieto", ServiceStartMode.Manual), Svc("Parado", ServiceStartMode.Disabled) };
        var decisions = DependencyValidator.Validate(inventory,
        [
            new("Dnscache", PlannedStart.Disabled, true),
            new("NaoExiste", PlannedStart.Manual, false),
            new("Quieto", PlannedStart.Manual, false),
            new("Parado", PlannedStart.Disabled, false),
        ]);
        Assert.Equal(PlanVerdict.Blocked, decisions[0].Verdict);
        Assert.Equal(PlanVerdict.NotPresent, decisions[1].Verdict);
        Assert.Equal(PlanVerdict.AlreadyDone, decisions[2].Verdict);
        Assert.Equal(PlanVerdict.AlreadyDone, decisions[3].Verdict);
    }

    [Fact]
    public void BootAndSystemServices_AreNeverTouched()
    {
        var inventory = new[] { Svc("Drv", ServiceStartMode.Boot), Svc("Sys", ServiceStartMode.System) };
        var decisions = DependencyValidator.Validate(inventory, [new("Drv", PlannedStart.Manual, false), new("Sys", PlannedStart.Disabled, true)]);
        Assert.All(decisions, d => Assert.Equal(PlanVerdict.Blocked, d.Verdict));
    }

    // ---------- Catálogo ----------

    [Fact]
    public void Catalog_RulesAreSafeAndNeverTouchProtectedServices()
    {
        Assert.Equal(LeanCatalog.Rules.Count, LeanCatalog.Rules.Select(r => r.ServiceName).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(LeanCatalog.Rules, r =>
        {
            Assert.True(ComponentCatalog.IsSafeServiceName(r.ServiceName), r.ServiceName);
            Assert.False(DependencyValidator.IsProtected(r.ServiceName), r.ServiceName);
            Assert.False(string.IsNullOrWhiteSpace(r.Why), r.ServiceName);
            if (r.Level >= LeanLevel.Balanced && r.Risk != PimpMyWindows.Core.Tweaks.RiskLevel.Safe)
            {
                Assert.True(r.Warning is not null || r.Start == PlannedStart.Manual, r.ServiceName);
            }
        });
    }

    [Fact]
    public void Protected_ContainsSecurityUpdateAndCoreServices()
    {
        foreach (var name in new[] { "WinDefend", "wuauserv", "UsoSvc", "mpssvc", "BFE", "RpcSs", "Dnscache", "Audiosrv", "EventLog", "SecurityHealthService", "WaaSMedicSvc" })
        {
            Assert.True(DependencyValidator.IsProtected(name), name);
        }
    }

    [Fact]
    public void Levels_AreCumulative()
    {
        Assert.True(LeanCatalog.UpTo(LeanLevel.Light).Count < LeanCatalog.UpTo(LeanLevel.Balanced).Count);
        Assert.True(LeanCatalog.UpTo(LeanLevel.Balanced).Count < LeanCatalog.UpTo(LeanLevel.Extreme).Count);
        Assert.All(LeanCatalog.UpTo(LeanLevel.Light), r => Assert.Equal(LeanLevel.Light, r.Level));
    }

    [Fact]
    public void ToComponent_ReusesExistingCatalogItem_ForDisable_AndBuildsManualOtherwise()
    {
        var sysmain = LeanCatalog.Rules.Single(r => r.ServiceName == "SysMain");
        Assert.Equal("svc.sysmain", LeanCatalog.ToComponent(sysmain).Id);

        var manual = LeanCatalog.ToComponent(sysmain with { Start = PlannedStart.Manual });
        Assert.Equal("lean.sysmain", manual.Id);
        Assert.Equal(ServiceStartType.Manual, manual.OptimizedStart);
        Assert.Matches("^[a-z0-9][a-z0-9.-]*$", manual.Id);
    }

    // ---------- Terceiros ----------

    [Fact]
    public void ThirdParty_FindsAutoServicesOutsideWindows_AndSkipsSecurityAndDevices()
    {
        var inventory = new[]
        {
            Svc("AdobeUpdateService", exe: @"C:\Program Files (x86)\Adobe\update.exe"),
            Svc("LauncherHelper", exe: @"C:\Program Files\Jogos\helper.exe"),
            Svc("KasperskyAV", exe: @"C:\Program Files\Kaspersky\avp.exe"),
            Svc("RtkAudioUniversalService", exe: @"C:\Windows\System32\DriverStore\x\RtkAudUService64.exe"),
            Svc("EdgeThing", exe: @"C:\Program Files (x86)\Microsoft\Edge\x.exe"),
            Svc("WinSvc", exe: @"C:\Windows\System32\svchost.exe"),
            Svc("JaManual", ServiceStartMode.Manual, exe: @"C:\Program Files\Foo\foo.exe"),
            Svc("Backup4All", exe: @"C:\Program Files\Foo\backup.exe"),
            Svc("Com Espaço", exe: @"C:\Program Files\Foo\e.exe"),
        };

        var found = ThirdPartyServices.Find(inventory, @"C:\Windows");

        Assert.Equal(new[] { "AdobeUpdateService", "LauncherHelper" }, found.Select(f => f.Service.Name).ToArray());
        Assert.Equal(ThirdPartyAdvice.Recommended, found[0].Advice);
        Assert.Equal(ThirdPartyAdvice.Neutral, found[1].Advice);
    }

    [Fact]
    public void ThirdParty_Component_IsManualAndHasASafeId()
    {
        var candidate = new ThirdPartyCandidate(Svc("Meu_Servico.v2", exe: @"C:\P\a.exe"), ThirdPartyAdvice.Neutral, "x");
        var component = ThirdPartyServices.ToComponent(candidate);
        Assert.Equal(ServiceStartType.Manual, component.OptimizedStart);
        Assert.Matches("^[a-z0-9][a-z0-9.-]*$", component.Id);
    }

    // ---------- Planejador ----------

    [Fact]
    public void Planner_EstimatesMemory_AndDowngradesWhereNeeded()
    {
        var inventory = new[]
        {
            Svc("WSearch", memory: 100_000_000),
            Svc("SysMain", memory: 40_000_000),
            Svc("Cliente", dependsOn: "SysMain"),
            Svc("DoSvc", memory: 10_000_000),
        };
        var rules = new[]
        {
            Rule("WSearch"),
            Rule("SysMain"),
            Rule("DoSvc", PlannedStart.Manual),
        };

        var plan = LeanPlanner.Build(inventory, rules, [], hasRealPrinter: true);

        Assert.Equal(3, plan.ChangeCount);
        Assert.Equal(PlanVerdict.DowngradedToManual, plan.Items.Single(i => i.Component.Target == "SysMain").Decision.Verdict);
        Assert.Equal(150_000_000, plan.EstimatedBytes);
    }

    [Fact]
    public void Planner_PrinterCondition_ProtectsMachinesWithPrinters()
    {
        var inventory = new[] { Svc("Spooler") };
        var rules = new[] { Rule("Spooler", condition: LeanCondition.NoPrinter) };

        Assert.Equal(0, LeanPlanner.Build(inventory, rules, [], hasRealPrinter: true).ChangeCount);
        Assert.Equal(1, LeanPlanner.Build(inventory, rules, [], hasRealPrinter: false).ChangeCount);
    }

    [Fact]
    public void Planner_IncludesChosenThirdPartyAsManual()
    {
        var third = new ThirdPartyCandidate(Svc("AppHelper", exe: @"C:\P\a.exe", memory: 5_000_000), ThirdPartyAdvice.Neutral, "x");
        var plan = LeanPlanner.Build([third.Service], [], [third], hasRealPrinter: true);

        var item = Assert.Single(plan.Items);
        Assert.True(item.WillChange);
        Assert.Equal(ServiceStartType.Manual, item.Component.OptimizedStart);
        Assert.Equal(5_000_000, plan.EstimatedBytes);
    }

    [Fact]
    public void Planner_DoesNotCountMemoryOfStoppedServices()
    {
        var plan = LeanPlanner.Build([Svc("DoSvc", running: false, memory: 99)], [Rule("DoSvc", PlannedStart.Manual)], [], true);
        Assert.Equal(0, plan.EstimatedBytes);
        Assert.Equal(1, plan.ChangeCount);
    }

    // ---------- Roteiro de restauração ----------

    [Fact]
    public void RestoreScript_ListsOnlySavedOriginals_WithTheRightStartType()
    {
        var a = ThirdPartyServices.ToComponent(new ThirdPartyCandidate(Svc("Alfa", exe: @"C:\P\a.exe"), ThirdPartyAdvice.Neutral, "x"));
        var b = ThirdPartyServices.ToComponent(new ThirdPartyCandidate(Svc("Beta", exe: @"C:\P\b.exe"), ThirdPartyAdvice.Neutral, "x"));
        var c = ThirdPartyServices.ToComponent(new ThirdPartyCandidate(Svc("Gama", exe: @"C:\P\c.exe"), ThirdPartyAdvice.Neutral, "x"));
        var task = ComponentCatalog.All.First(x => x.Kind == ComponentKind.ScheduledTask);

        var script = RestoreScriptWriter.Build(
            [a, b, c, task],
            new Dictionary<string, int> { [a.Id] = 2, [b.Id] = 5, [task.Id] = 1 },
            new DateTime(2026, 12, 9, 10, 0, 0));

        Assert.Contains("sc config \"Alfa\" start= auto", script);
        Assert.Contains("sc config \"Beta\" start= delayed-auto", script);
        Assert.DoesNotContain("Gama", script);
        Assert.Contains($"schtasks /Change /TN \"{task.Target}\" /ENABLE", script);
        Assert.All(script.Split("\r\n", StringSplitOptions.RemoveEmptyEntries), l => Assert.True(l.All(ch => ch < 128), l));
    }

    [Fact]
    public void RestoreScript_RefusesUnsafeNames()
    {
        var bad = new ManagedComponent("x.bad", ComponentKind.Service, "A\" & calc & \"", "n", "s", "d",
            PimpMyWindows.Core.Tweaks.RiskLevel.Safe, PimpMyWindows.Core.Tweaks.UserMode.Basic);
        var script = RestoreScriptWriter.Build([bad], new Dictionary<string, int> { ["x.bad"] = 2 }, DateTime.Now);
        Assert.DoesNotContain("calc", script);
        Assert.Contains("Nada para restaurar", script);
    }

    // ---------- Impressora ----------

    [Fact]
    public void PrinterCheck_IgnoresVirtualPrinters_AndFailsSafe()
    {
        var virtualOnly = new Q();
        virtualOnly.Services.Add(Row(("Name", "Microsoft Print to PDF")));
        virtualOnly.Services.Add(Row(("Name", "OneNote (Desktop)")));
        Assert.False(PrinterCheck.HasRealPrinter(new PrinterQ(virtualOnly.Services)));

        var real = new Q();
        real.Services.Add(Row(("Name", "HP LaserJet 400")));
        Assert.True(PrinterCheck.HasRealPrinter(new PrinterQ(real.Services)));

        Assert.True(PrinterCheck.HasRealPrinter(new PrinterQ(null)));
    }

    private sealed class PrinterQ(List<Dictionary<string, object?>>? rows) : ISystemQuery
    {
        public IReadOnlyList<IReadOnlyDictionary<string, object?>> Query(string scope, string wql) =>
            rows ?? throw new InvalidOperationException("sem acesso");
    }

    // ---------- Aplicação de Manual pelo ComponentService ----------

    private sealed class ScFake : IProcessRunner
    {
        public string Start { get; set; } = "auto";

        public List<string[]> Calls { get; } = [];

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var args = arguments.ToArray();
            Calls.Add(args);
            if (args[0] == "qc")
            {
                var text = Start switch { "auto" => "2   AUTO_START", "demand" => "3   DEMAND_START", _ => "4   DISABLED" };
                return Task.FromResult(new ProcessResult(0, $"        START_TYPE         : {text}\r\n"));
            }

            Start = args[3];
            return Task.FromResult(new ProcessResult(0, "ok"));
        }
    }

    [Fact]
    public async Task ComponentService_ManualTarget_UsesDemandAndRestoresAuto()
    {
        var fake = new ScFake();
        var state = Path.Combine(Path.GetTempPath(), "pmw-lean-" + Guid.NewGuid().ToString("N"), "c.json");
        var service = new ComponentService(fake, state, () => true, new NullActionLog());
        var component = LeanCatalog.ToComponent(LeanCatalog.Rules.Single(r => r.ServiceName == "DoSvc"));

        Assert.Equal(ComponentState.Default, (await service.GetStatusAsync(component)).State);
        Assert.True((await service.ApplyAsync(component)).Success);
        Assert.Equal("demand", fake.Start);
        Assert.Equal(ComponentState.Optimized, (await service.GetStatusAsync(component)).State);
        Assert.Equal(2, service.SavedOriginals()[component.Id]);

        Assert.True((await service.RevertAsync(component)).Success);
        Assert.Equal("auto", fake.Start);
    }

    [Fact]
    public async Task ComponentService_ManualTarget_TreatsDisabledAsAlreadyOptimized()
    {
        var fake = new ScFake { Start = "disabled" };
        var service = new ComponentService(fake, Path.Combine(Path.GetTempPath(), "pmw-lean2-" + Guid.NewGuid().ToString("N"), "c.json"), () => true, new NullActionLog());
        var component = LeanCatalog.ToComponent(LeanCatalog.Rules.Single(r => r.ServiceName == "DoSvc"));
        Assert.Equal(ComponentState.Optimized, (await service.GetStatusAsync(component)).State);
    }
}
