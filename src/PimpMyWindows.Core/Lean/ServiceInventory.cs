using System.Text.RegularExpressions;
using PimpMyWindows.Core.Diagnostics;

namespace PimpMyWindows.Core.Lean;

public enum ServiceStartMode
{
    Unknown,
    Boot,
    System,
    Auto,
    Manual,
    Disabled,
}

/// <summary>Um serviço do Windows como ele está agora, com quem ele precisa e quanta memória usa.</summary>
public sealed record ServiceEntry(
    string Name,
    string DisplayName,
    ServiceStartMode StartMode,
    bool DelayedAuto,
    bool IsRunning,
    int ProcessId,
    string? ExecutablePath,
    long? MemoryBytes,
    IReadOnlyList<string> DependsOn);

/// <summary>Lê, só para ver, os serviços do Windows (WMI). Não altera nada.</summary>
public sealed partial class ServiceInventoryService
{
    private const string Cimv2 = @"root\cimv2";
    private readonly ISystemQuery _query;

    public ServiceInventoryService(ISystemQuery query)
    {
        _query = query;
    }

    public IReadOnlyList<ServiceEntry> Read()
    {
        var services = _query.Query(Cimv2,
            "SELECT Name, DisplayName, StartMode, State, ProcessId, DelayedAutoStart, PathName, ServiceType FROM Win32_Service");
        var links = Safe(() => _query.Query(Cimv2, "SELECT Antecedent, Dependent FROM Win32_DependentService"));
        var processes = Safe(() => _query.Query(Cimv2, "SELECT ProcessId, WorkingSetSize FROM Win32_Process"));

        // Quem depende de quem: "Dependent" precisa de "Antecedent".
        var dependsOn = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in links)
        {
            var needed = NameOf(link.Text("Antecedent"));
            var needer = NameOf(link.Text("Dependent"));
            if (needed is null || needer is null)
            {
                continue;
            }

            if (!dependsOn.TryGetValue(needer, out var list))
            {
                dependsOn[needer] = list = [];
            }

            list.Add(needed);
        }

        var memoryByPid = processes
            .Select(p => (Pid: (int?)p.Long("ProcessId"), Bytes: p.Long("WorkingSetSize")))
            .Where(p => p.Pid is > 0 && p.Bytes is > 0)
            .GroupBy(p => p.Pid!.Value)
            .ToDictionary(g => g.Key, g => g.First().Bytes!.Value);

        var rows = services
            .Select(s => (Row: s, Pid: (int)(s.Long("ProcessId") ?? 0), Running: s.Text("State").Equals("Running", StringComparison.OrdinalIgnoreCase)))
            .Where(s => s.Row.Text("Name").Length > 0)
            .ToList();

        // Memória só tem sentido quando o processo é só daquele serviço; se vários dividem o mesmo, não dá para saber de quem é.
        var servicesPerPid = rows.Where(r => r.Running && r.Pid > 0).GroupBy(r => r.Pid).ToDictionary(g => g.Key, g => g.Count());

        var known = rows.Select(r => r.Row.Text("Name")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = rows.Select(r =>
        {
            var name = r.Row.Text("Name");
            long? memory = r.Running && r.Pid > 0 && servicesPerPid.GetValueOrDefault(r.Pid) == 1 && memoryByPid.TryGetValue(r.Pid, out var bytes)
                ? bytes
                : null;
            return new ServiceEntry(
                name,
                r.Row.Text("DisplayName"),
                ParseMode(r.Row.Text("StartMode")),
                r.Row.Bool("DelayedAutoStart") ?? false,
                r.Running,
                r.Pid,
                ExecutableOf(r.Row.Text("PathName")),
                memory,
                dependsOn.TryGetValue(name, out var needs) ? needs : []);
        }).ToList();

        // Quem depende de um serviço mas não é um serviço comum (em geral um driver) entra como "desconhecido":
        // assim o validador não consegue confirmar que é seguro e, por cautela, não deixa desativar aquilo de que ele precisa.
        foreach (var (needer, needs) in dependsOn.Where(d => !known.Contains(d.Key)))
        {
            result.Add(new ServiceEntry(needer, "(driver) " + needer, ServiceStartMode.Unknown, false, false, 0, null, null, needs));
        }

        return result;
    }

    public static ServiceStartMode ParseMode(string text) => text.ToLowerInvariant() switch
    {
        "boot" => ServiceStartMode.Boot,
        "system" => ServiceStartMode.System,
        "auto" => ServiceStartMode.Auto,
        "manual" => ServiceStartMode.Manual,
        "disabled" => ServiceStartMode.Disabled,
        _ => ServiceStartMode.Unknown,
    };

    /// <summary>Extrai o nome do serviço de uma referência WMI como <c>\\PC\root\cimv2:Win32_Service.Name="Dnscache"</c>.</summary>
    public static string? NameOf(string reference)
    {
        var match = ReferenceName().Match(reference);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>Caminho do executável a partir da linha de comando do serviço, com ou sem aspas.</summary>
    public static string? ExecutableOf(string pathName)
    {
        var text = pathName.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : null;
        }

        var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? text[..(exe + 4)] : text.Split(' ')[0];
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> Safe(
        Func<IReadOnlyList<IReadOnlyDictionary<string, object?>>> query)
    {
        try
        {
            return query();
        }
        catch (InvalidOperationException)
        {
            // Sem dependências ou memória: o planejador então trata tudo com mais cautela.
            return [];
        }
    }

    [GeneratedRegex("Win32_\\w+\\.Name=\\\\?\"([^\"\\\\]+)\\\\?\"", RegexOptions.IgnoreCase)]
    private static partial Regex ReferenceName();
}
