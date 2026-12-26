using System.Text;
using PimpMyWindows.Core.Components;
using PimpMyWindows.Core.Diagnostics;

namespace PimpMyWindows.Core.Lean;

public sealed record LeanPlanItem(ManagedComponent Component, DependencyDecision Decision, string? Warning, long? EstimatedBytes)
{
    public bool WillChange => Decision.Verdict is PlanVerdict.Apply or PlanVerdict.DowngradedToManual;
}

public sealed record LeanPlan(IReadOnlyList<LeanPlanItem> Items)
{
    public IEnumerable<LeanPlanItem> ToApply => Items.Where(i => i.WillChange);

    public int ChangeCount => ToApply.Count();

    /// <summary>Memória que esses serviços ocupam hoje. É o máximo que se libera: serviços em Manual podem voltar a ligar se algo pedir.</summary>
    public long EstimatedBytes => ToApply.Sum(i => i.EstimatedBytes ?? 0);
}

/// <summary>Monta o plano do Modo Extremo: aplica regras, confere dependências e estima o ganho. Não altera nada.</summary>
public static class LeanPlanner
{
    public static LeanPlan Build(
        IReadOnlyList<ServiceEntry> inventory,
        IReadOnlyList<LeanRule> rules,
        IReadOnlyList<ThirdPartyCandidate> chosenThirdParty,
        bool hasRealPrinter)
    {
        var byName = inventory.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        var skipped = new List<LeanPlanItem>();
        var active = new List<(LeanRule? Rule, ThirdPartyCandidate? Third, PlanRequest Request)>();

        foreach (var rule in rules)
        {
            if (rule.Condition == LeanCondition.NoPrinter && hasRealPrinter)
            {
                skipped.Add(new LeanPlanItem(
                    LeanCatalog.ToComponent(rule),
                    new DependencyDecision(rule.ServiceName, null, PlanVerdict.Blocked, "Este computador tem impressora: o serviço é necessário."),
                    rule.Warning,
                    null));
                continue;
            }

            active.Add((rule, null, new PlanRequest(rule.ServiceName, rule.Start, rule.AllowManualFallback)));
        }

        foreach (var candidate in chosenThirdParty)
        {
            active.Add((null, candidate, new PlanRequest(candidate.Service.Name, PlannedStart.Manual, false)));
        }

        var decisions = DependencyValidator.Validate(inventory, active.Select(a => a.Request).ToList());
        var items = new List<LeanPlanItem>(skipped);
        for (var i = 0; i < active.Count; i++)
        {
            var (rule, third, request) = active[i];
            var decision = decisions[i];
            var component = third is not null
                ? ThirdPartyServices.ToComponent(third)
                : LeanCatalog.ToComponent(decision.Effective == PlannedStart.Manual && rule!.Start == PlannedStart.Disabled
                    ? rule with { Start = PlannedStart.Manual }
                    : rule!);
            long? memory = decision.Verdict is PlanVerdict.Apply or PlanVerdict.DowngradedToManual
                && byName.TryGetValue(request.ServiceName, out var entry) && entry.IsRunning
                    ? entry.MemoryBytes
                    : null;
            items.Add(new LeanPlanItem(component, decision, rule?.Warning ?? component.Warning, memory));
        }

        return new LeanPlan(items);
    }
}

/// <summary>Gera o roteiro <c>.cmd</c> que devolve cada serviço ao que era, mesmo se o programa não abrir mais (por exemplo, no Modo Seguro).</summary>
public static class RestoreScriptWriter
{
    public static string Build(
        IReadOnlyList<ManagedComponent> components,
        IReadOnlyDictionary<string, int> originals,
        DateTime nowLocal)
    {
        var script = new StringBuilder();
        script.AppendLine("@echo off");
        script.AppendLine("rem Pimp my Windows - roteiro de restauracao de servicos e tarefas");
        script.AppendLine($"rem Gerado em {nowLocal:yyyy-MM-dd HH:mm}. Execute como administrador (funciona tambem no Modo Seguro).");
        script.AppendLine("echo Restaurando servicos e tarefas ao estado original...");

        var lines = 0;
        foreach (var component in components)
        {
            if (!originals.TryGetValue(component.Id, out var original))
            {
                continue;
            }

            if (component.Kind == ComponentKind.Service && ComponentCatalog.IsSafeServiceName(component.Target))
            {
                var keyword = original switch { 2 => "auto", 5 => "delayed-auto", _ => "demand" };
                script.AppendLine($"sc config \"{component.Target}\" start= {keyword}");
                lines++;
            }
            else if (component.Kind == ComponentKind.ScheduledTask && ComponentCatalog.IsSafeTaskPath(component.Target))
            {
                script.AppendLine($"schtasks /Change /TN \"{component.Target}\" /ENABLE");
                lines++;
            }
        }

        script.AppendLine(lines == 0 ? "echo Nada para restaurar." : "echo Pronto. Reinicie o computador para concluir.");
        script.AppendLine("pause");
        return script.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
    }
}

public static class PrinterCheck
{
    private static readonly string[] VirtualWords =
        ["pdf", "xps", "onenote", "fax", "document writer", "print to", "imprimir em", "send to", "enviar para", "microsoft print"];

    /// <summary>Verdadeiro se existe alguma impressora de verdade. Na dúvida (consulta falhou), responde verdadeiro, que é o lado seguro.</summary>
    public static bool HasRealPrinter(ISystemQuery query)
    {
        try
        {
            var printers = query.Query(@"root\cimv2", "SELECT Name FROM Win32_Printer");
            return printers.Any(p => !VirtualWords.Any(w => p.Text("Name").Contains(w, StringComparison.OrdinalIgnoreCase)));
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }
}
