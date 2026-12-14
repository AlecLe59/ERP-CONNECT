using System.Text;
using ErpConnect.Connectors.Sdk;
using MimeKit;

namespace ErpConnect.Connectors;

/// <summary>
/// Contrôle de l'expéditeur d'un courriel avant d'en lire les pièces jointes. L'adresse « From » d'un courriel se falsifie
/// sans effort : un filtre « l'expéditeur contient » n'authentifie rien. On s'appuie donc sur le verdict que le serveur de
/// messagerie destinataire a inscrit dans l'en-tête <c>Authentication-Results</c> (RFC 8601) : DMARC doit valoir « pass »
/// pour le domaine de l'adresse « From ». Seul l'en-tête le plus haut est lu, car c'est le dernier ajouté, par le serveur
/// qui a reçu le message ; les en-têtes plus bas peuvent venir de l'expéditeur lui-même.
/// Réglages de la connexion (donc de l'administrateur, pas du concepteur du flux) :
/// <list type="bullet">
/// <item><c>senderCheck</c> : <c>dmarc</c> (défaut) ou <c>none</c> (à réserver à une boîte dont personne d'extérieur ne connaît l'adresse) ;</item>
/// <item><c>authServId</c> : identifiant du serveur qui inscrit le verdict (par exemple <c>mx.google.com</c>) ; s'il est donné, un
/// en-tête d'un autre serveur est refusé ;</item>
/// <item><c>trustedSenders</c> : adresses exactes autorisées, séparées par des virgules ; vide = toute adresse authentifiée.</item>
/// </list>
/// </summary>
internal sealed class MailSenderPolicy
{
    private readonly bool _requireDmarc;
    private readonly string? _authServId;
    private readonly HashSet<string> _trusted;

    private MailSenderPolicy(bool requireDmarc, string? authServId, HashSet<string> trusted)
    {
        _requireDmarc = requireDmarc;
        _authServId = authServId;
        _trusted = trusted;
    }

    public static IReadOnlyList<ConfigField> Fields { get; } =
    [
        new("senderCheck", "Contrôle de l'expéditeur", ConfigFieldType.Choice, Default: "dmarc", Choices: ["dmarc", "none"],
            Help: "dmarc : seuls les courriels dont le serveur de réception certifie l'expéditeur (DMARC « pass ») sont lus. "
                + "none : aucun contrôle, l'adresse d'expéditeur peut être usurpée."),
        new("authServId", "Serveur qui certifie l'expéditeur", ConfigFieldType.Text,
            Help: "Facultatif. Par exemple mx.google.com. Si renseigné, un verdict inscrit par un autre serveur est refusé."),
        new("trustedSenders", "Expéditeurs autorisés", ConfigFieldType.Text,
            Help: "Facultatif. Adresses exactes séparées par des virgules ; les autres courriels sont ignorés."),
    ];

    public static MailSenderPolicy Create(ConnectorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var mode = settings.Get("senderCheck") ?? "dmarc";
        if (mode is not ("dmarc" or "none"))
        {
            throw new ConnectorException(ErrorKind.Permanent, "Contrôle de l'expéditeur : dmarc ou none.");
        }

        var trusted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in (settings.Get("trustedSenders") ?? string.Empty).Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!MailboxAddress.TryParse(item, out var mailbox) || string.IsNullOrEmpty(mailbox.Domain))
            {
                throw new ConnectorException(ErrorKind.Permanent, $"Expéditeur autorisé invalide : {item}.");
            }

            trusted.Add(mailbox.Address);
        }

        var serv = settings.Get("authServId");
        return new MailSenderPolicy(mode == "dmarc", string.IsNullOrWhiteSpace(serv) ? null : serv.Trim(), trusted);
    }

    /// <summary>En-têtes à demander au serveur pour décider.</summary>
    public static IReadOnlyList<HeaderId> RequiredHeaders { get; } = [HeaderId.From, HeaderId.AuthenticationResults];

    /// <summary>Motif du refus, ou null si le courriel peut être lu.</summary>
    public string? Reject(HeaderList? headers)
    {
        if (headers is null)
        {
            return "en-têtes du courriel non reçus du serveur";
        }

        var fromIndex = headers.IndexOf(HeaderId.From);
        if (fromIndex < 0 || headers.Count(h => h.Id == HeaderId.From) != 1
            || !InternetAddressList.TryParse(headers[fromIndex].Value, out var list)
            || list.Count != 1 || list[0] is not MailboxAddress from || string.IsNullOrEmpty(from.Domain))
        {
            return "expéditeur absent, multiple ou illisible";
        }

        if (_trusted.Count > 0 && !_trusted.Contains(from.Address))
        {
            return "expéditeur hors de la liste autorisée";
        }

        if (!_requireDmarc)
        {
            return null;
        }

        var arIndex = headers.IndexOf(HeaderId.AuthenticationResults);
        if (arIndex < 0)
        {
            return "aucun verdict d'authentification du serveur de réception";
        }

        var verdict = AuthenticationResultsHeader.Parse(headers[arIndex].Value);
        if (_authServId is not null && !string.Equals(verdict.ServId, _authServId, StringComparison.OrdinalIgnoreCase))
        {
            return "verdict d'authentification inscrit par un autre serveur que celui attendu";
        }

        var dmarc = verdict.Results.FirstOrDefault(r => r.Method == "dmarc");
        if (dmarc is null || dmarc.Result != "pass")
        {
            return "DMARC n'est pas « pass » pour cet expéditeur";
        }

        if (!dmarc.Properties.TryGetValue("header.from", out var domain) || !string.Equals(domain, from.Domain, StringComparison.OrdinalIgnoreCase))
        {
            return "le domaine certifié par DMARC n'est pas celui de l'expéditeur";
        }

        return null;
    }
}

/// <summary>
/// Lecture prudente d'un en-tête Authentication-Results (RFC 8601) : commentaires entre parenthèses retirés (ils peuvent
/// contenir « dmarc=pass » sans valeur), identifiant du serveur facultatif (Microsoft 365 l'omet), méthodes en minuscules.
/// </summary>
internal sealed record AuthenticationResultsHeader(string? ServId, IReadOnlyList<AuthenticationMethodResult> Results)
{
    public static AuthenticationResultsHeader Parse(string? value)
    {
        var text = StripComments(value ?? string.Empty);
        var parts = SplitOutsideQuotes(text, ';');
        string? servId = null;
        var start = 0;
        if (parts.Count > 0)
        {
            var first = parts[0].Trim();
            if (first.Length > 0 && !first.Contains('=', StringComparison.Ordinal))
            {
                servId = first.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                start = 1;
            }
        }

        var results = new List<AuthenticationMethodResult>();
        for (var i = start; i < parts.Count; i++)
        {
            var tokens = SplitOutsideQuotes(parts[i].Trim(), ' ').Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
            if (tokens.Count == 0)
            {
                continue;
            }

            var eq = tokens[0].IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                continue; // « none » ou valeur illisible : aucune méthode
            }

            var method = tokens[0][..eq].Split('/')[0].Trim().ToLowerInvariant();
            var result = Unquote(tokens[0][(eq + 1)..]).ToLowerInvariant();
            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var token in tokens.Skip(1))
            {
                var e = token.IndexOf('=', StringComparison.Ordinal);
                if (e > 0)
                {
                    props.TryAdd(token[..e].Trim(), Unquote(token[(e + 1)..]));
                }
            }

            results.Add(new AuthenticationMethodResult(method, result, props));
        }

        return new AuthenticationResultsHeader(servId, results);
    }

    private static string Unquote(string s)
    {
        var t = s.Trim();
        return t.Length >= 2 && t[0] == '"' && t[^1] == '"' ? t[1..^1] : t;
    }

    /// <summary>Retire les commentaires (imbriqués) hors des chaînes entre guillemets.</summary>
    internal static string StripComments(string s)
    {
        var sb = new StringBuilder(s.Length);
        var depth = 0;
        var quoted = false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\\' && i + 1 < s.Length && (quoted || depth > 0))
            {
                if (depth == 0)
                {
                    sb.Append(c).Append(s[i + 1]);
                }

                i++;
                continue;
            }

            if (depth == 0 && c == '"')
            {
                quoted = !quoted;
                sb.Append(c);
            }
            else if (!quoted && c == '(')
            {
                depth++;
            }
            else if (!quoted && c == ')' && depth > 0)
            {
                depth--;
            }
            else if (depth == 0)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static List<string> SplitOutsideQuotes(string s, char separator)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        foreach (var c in s)
        {
            if (c == '"')
            {
                quoted = !quoted;
            }

            if (c == separator && !quoted)
            {
                parts.Add(sb.ToString());
                sb.Clear();
            }
            else
            {
                sb.Append(c is '\t' or '\r' or '\n' ? ' ' : c);
            }
        }

        parts.Add(sb.ToString());
        return parts;
    }
}

internal sealed record AuthenticationMethodResult(string Method, string Result, IReadOnlyDictionary<string, string> Properties);
