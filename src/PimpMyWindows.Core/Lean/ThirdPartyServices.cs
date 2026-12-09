using System.Text.RegularExpressions;
using PimpMyWindows.Core.Components;
using PimpMyWindows.Core.Tweaks;

namespace PimpMyWindows.Core.Lean;

public enum ThirdPartyAdvice
{
    /// <summary>Parece seguro passar para manual (atualizador, telemetria...).</summary>
    Recommended,

    /// <summary>Não dá para saber o que faz; fica a critério da pessoa.</summary>
    Neutral,
}

public sealed record ThirdPartyCandidate(ServiceEntry Service, ThirdPartyAdvice Advice, string Reason);

/// <summary>
/// Encontra serviços de programas que não são do Windows e iniciam sozinhos. É aqui que mora a maior parte do ganho
/// em computadores usados há tempo: atualizadores, helpers de lojas de jogos e utilitários de fabricantes.
/// Segurança (antivírus, firewall) e drivers de vídeo, áudio e entrada nunca são oferecidos.
/// </summary>
public static partial class ThirdPartyServices
{
    private static readonly string[] MicrosoftPathMarkers =
    [
        @"\microsoft\", @"\windows defender\", @"\windowsapps\", @"\microsoft office\", @"\windows kits\",
        @"\common files\microsoft shared\", @"\microsoft shared\", @"\microsoft security", @"\windows nt\",
    ];

    private static readonly string[] NeverOfferWords =
    [
        // segurança
        "antivirus", "antivírus", "defender", "security", "firewall", "kaspersky", "norton", "avast", "avg", "eset", "bitdefender",
        "mcafee", "malwarebytes", "sophos", "crowdstrike", "trend micro", "windows defender", "endpoint", "vpn", "wireguard", "openvpn",
        // dispositivos e drivers do dia a dia
        "audio", "áudio", "realtek", "nvidia display", "nvdisplay", "nvcontainer", "amd external", "radeon", "intel(r) graphics", "igfx",
        "bluetooth", "wacom", "touchpad", "synaptics", "elan", "keyboard", "mouse", "fingerprint", "biometric",
        // backup e sincronização (podem perder dados se pararem)
        "backup", "onedrive", "dropbox", "sync", "acronis", "veeam",
        // remoto e virtualização
        "remote", "teamviewer", "anydesk", "vmware", "virtualbox", "hyper-v", "docker",
    ];

    public static IReadOnlyList<ThirdPartyCandidate> Find(IReadOnlyList<ServiceEntry> inventory, string windowsDirectory)
    {
        var windows = windowsDirectory.TrimEnd('\\').ToLowerInvariant() + "\\";
        var candidates = new List<ThirdPartyCandidate>();

        foreach (var service in inventory)
        {
            if (service.StartMode != ServiceStartMode.Auto
                || !ComponentCatalog.IsSafeServiceName(service.Name)
                || DependencyValidator.IsProtected(service.Name)
                || LeanCatalog.Rules.Any(r => r.ServiceName.Equals(service.Name, StringComparison.OrdinalIgnoreCase))
                || ComponentCatalog.All.Any(c => c.Kind == ComponentKind.Service && c.Target.Equals(service.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var path = service.ExecutablePath?.ToLowerInvariant();
            if (path is null || path.StartsWith(windows, StringComparison.Ordinal) || MicrosoftPathMarkers.Any(path.Contains))
            {
                continue;
            }

            var text = $"{service.Name} {service.DisplayName} {path}".ToLowerInvariant();
            if (NeverOfferWords.Any(text.Contains))
            {
                continue;
            }

            candidates.Add(Looks(text)
                ? new ThirdPartyCandidate(service, ThirdPartyAdvice.Recommended, "Parece um atualizador ou coletor de dados: pode ligar só quando precisar.")
                : new ThirdPartyCandidate(service, ThirdPartyAdvice.Neutral, "Serviço de um programa instalado. Passar para manual faz o Windows ligá-lo só quando o programa pedir."));
        }

        return candidates.OrderBy(c => c.Advice).ThenByDescending(c => c.Service.MemoryBytes ?? 0).ToList();
    }

    public static ManagedComponent ToComponent(ThirdPartyCandidate candidate) =>
        new(
            "tp." + candidate.Service.Name.ToLowerInvariant().Replace('_', '-'),
            ComponentKind.Service,
            candidate.Service.Name,
            candidate.Service.DisplayName.Length > 0 ? candidate.Service.DisplayName : candidate.Service.Name,
            candidate.Reason,
            candidate.Reason,
            RiskLevel.Moderate,
            UserMode.Technical,
            ServiceStartType.Auto,
            "Se o programa deixar de funcionar direito, use Restaurar.",
            RestartRequirement.Restart,
            ServiceStartType.Manual);

    private static bool Looks(string text) => RecommendedWords().IsMatch(text);

    [GeneratedRegex(@"updat|telemetr|analytic|crash ?report|customer experience")]
    private static partial Regex RecommendedWords();
}
