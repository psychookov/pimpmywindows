namespace PimpMyWindows.Core.Lean;

public enum PlannedStart
{
    Manual,
    Disabled,
}

public enum PlanVerdict
{
    /// <summary>Pode aplicar como pedido.</summary>
    Apply,

    /// <summary>Não pode desativar porque algo que continua ativo depende dele; vai para Manual, que é seguro.</summary>
    DowngradedToManual,

    /// <summary>Não existe neste Windows.</summary>
    NotPresent,

    /// <summary>Já está como desejado, ou desativado pelo próprio usuário: não mexe.</summary>
    AlreadyDone,

    /// <summary>Barrado por segurança (dependência, protegido ou condição do computador).</summary>
    Blocked,
}

public sealed record PlanRequest(string ServiceName, PlannedStart Start, bool AllowManualFallback);

public sealed record DependencyDecision(string ServiceName, PlannedStart? Effective, PlanVerdict Verdict, string Reason);

/// <summary>
/// Confere se dá para desativar cada serviço sem quebrar outro. A regra é conservadora:
/// <b>Manual</b> é sempre seguro (o Windows inicia o serviço sozinho quando alguém precisa dele),
/// mas <b>Desativado</b> só passa se todo serviço que depende dele também ficar desativado.
/// </summary>
public static class DependencyValidator
{
    /// <summary>Serviços que nunca podem ser mexidos, nem se um dia alguém os colocar na lista por engano.</summary>
    public static readonly IReadOnlySet<string> Protected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Base do sistema
        "RpcSs", "RpcEptMapper", "DcomLaunch", "LSM", "SamSs", "lsass", "Winmgmt", "EventLog", "EventSystem", "PlugPlay", "Power",
        "ProfSvc", "UserManager", "Schedule", "SENS", "gpsvc", "CryptSvc", "TrustedInstaller", "BrokerInfrastructure", "StateRepository",
        "CoreMessagingRegistrar", "TimeBrokerSvc", "StorSvc", "ShellHWDetection", "Themes", "UxSms", "Appinfo", "AppXSvc", "ClipSVC",
        "DsSvc", "SystemEventsBroker", "WpnService", "TextInputManagementService", "FontCache", "DispBrokerDesktopSvc",

        // Rede essencial
        "Dhcp", "Dnscache", "NlaSvc", "netprofm", "nsi", "LanmanWorkstation", "mpssvc", "BFE", "Wcmsvc", "WlanSvc", "Netman", "iphlpsvc",
        "WinHttpAutoProxySvc", "RmSvc", "DusmSvc", "lmhosts",

        // Áudio, vídeo e entrada
        "Audiosrv", "AudioEndpointBuilder", "AudioSrv", "MMCSS", "hidserv",

        // Segurança, Defender e atualização (nunca)
        "WinDefend", "WdNisSvc", "Sense", "SecurityHealthService", "wscsvc", "SgrmBroker", "wuauserv", "UsoSvc", "WaaSMedicSvc", "BITS",
        "BDESVC", "VaultSvc", "KeyIso", "CertPropSvc", "TokenBroker", "Netlogon", "SecurityHealthSvc",
    };

    public static bool IsProtected(string name) => Protected.Contains(name);

    public static IReadOnlyList<DependencyDecision> Validate(
        IReadOnlyList<ServiceEntry> inventory,
        IReadOnlyList<PlanRequest> requests)
    {
        var byName = inventory.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in inventory)
        {
            foreach (var needed in service.DependsOn)
            {
                if (!dependents.TryGetValue(needed, out var list))
                {
                    dependents[needed] = list = [];
                }

                list.Add(service.Name);
            }
        }

        var decisions = new Dictionary<string, DependencyDecision>(StringComparer.OrdinalIgnoreCase);
        var wantDisabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var request in requests)
        {
            if (IsProtected(request.ServiceName))
            {
                decisions[request.ServiceName] = new(request.ServiceName, null, PlanVerdict.Blocked, "Serviço protegido: o programa nunca mexe nele.");
            }
            else if (!byName.TryGetValue(request.ServiceName, out var entry))
            {
                decisions[request.ServiceName] = new(request.ServiceName, null, PlanVerdict.NotPresent, "Não existe neste Windows.");
            }
            else if (entry.StartMode is ServiceStartMode.Boot or ServiceStartMode.System or ServiceStartMode.Unknown)
            {
                decisions[request.ServiceName] = new(request.ServiceName, null, PlanVerdict.Blocked, "Serviço de inicialização do sistema.");
            }
            else if (entry.StartMode == ServiceStartMode.Disabled
                     || (request.Start == PlannedStart.Manual && entry.StartMode == ServiceStartMode.Manual))
            {
                decisions[request.ServiceName] = new(request.ServiceName, null, PlanVerdict.AlreadyDone, "Já está assim: nada a fazer.");
            }
            else if (request.Start == PlannedStart.Manual)
            {
                decisions[request.ServiceName] = new(request.ServiceName, PlannedStart.Manual, PlanVerdict.Apply, "Início manual: o Windows liga quando for preciso.");
            }
            else
            {
                wantDisabled.Add(request.ServiceName);
            }
        }

        // Pedidos de "Desativado": cada um só passa se tudo que depende dele também for desativado (ou já estiver desativado).
        // Repete até estabilizar, porque barrar um serviço pode barrar quem dependia da desativação conjunta.
        var blockedBy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool changed;
        do
        {
            changed = false;
            foreach (var name in wantDisabled.ToList())
            {
                var blockers = (dependents.GetValueOrDefault(name) ?? [])
                    .Where(d => !wantDisabled.Contains(d) && !IsAlreadyDisabled(byName, d))
                    .ToList();

                // Dependente que nem aparece na lista (por exemplo, um driver): não dá para conferir, então barra.
                if (blockers.Count > 0)
                {
                    blockedBy[name] = string.Join(", ", blockers.Take(3).Select(b => byName.TryGetValue(b, out var e) && e.DisplayName.Length > 0 ? e.DisplayName : b));
                    wantDisabled.Remove(name);
                    changed = true;
                }
            }
        }
        while (changed);

        foreach (var request in requests.Where(r => r.Start == PlannedStart.Disabled && !decisions.ContainsKey(r.ServiceName)))
        {
            if (wantDisabled.Contains(request.ServiceName))
            {
                decisions[request.ServiceName] = new(request.ServiceName, PlannedStart.Disabled, PlanVerdict.Apply, "Nenhum serviço ativo depende dele.");
            }
            else
            {
                var why = $"Desativar quebraria quem depende dele ({blockedBy.GetValueOrDefault(request.ServiceName)}).";
                decisions[request.ServiceName] = request.AllowManualFallback
                    ? new(request.ServiceName, PlannedStart.Manual, PlanVerdict.DowngradedToManual, why + " Vai para início manual, que é seguro.")
                    : new(request.ServiceName, null, PlanVerdict.Blocked, why);
            }
        }

        return requests.Select(r => decisions[r.ServiceName]).ToList();
    }

    private static bool IsAlreadyDisabled(Dictionary<string, ServiceEntry> byName, string name) =>
        byName.TryGetValue(name, out var entry) && entry.StartMode == ServiceStartMode.Disabled;
}
