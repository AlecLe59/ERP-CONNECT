using System.Text;
using System.Text.RegularExpressions;
using ErpConnect.Connectors.Sdk;

namespace ErpConnect.Connectors.Sql;

/// <summary>
/// Garde des requêtes SELECT libres d'une source. La transaction annulée et le compte en lecture seule restent les vraies
/// barrières ; cette garde ferme ce que la transaction ne couvre pas :
/// <list type="bullet">
/// <item>les effets hors transaction : appel de procédure (<c>EXEC</c>, <c>xp_</c>, <c>sp_</c>), accès à un autre serveur
/// (<c>OPENROWSET</c>, <c>dblink</c>, <c>UTL_HTTP</c>, nom en quatre parties d'un serveur lié), fichier écrit ou lu sur le serveur
/// (<c>INTO OUTFILE</c>, <c>lo_export</c>, <c>pg_read_file</c>), chemin réseau Windows (qui livre l'empreinte NTLM du compte de service) ;</item>
/// <item>la sortie de la transaction : SQL Server enchaîne plusieurs instructions sans point-virgule, et un <c>COMMIT</c> glissé
/// après le SELECT validerait l'écriture suivante ;</item>
/// <item>le SQL caché dans une chaîne puis exécuté (<c>query_to_xml</c>, <c>DBMS_XMLGEN</c>, <c>sp_executesql</c>) et les attentes
/// volontaires (<c>WAITFOR</c>, <c>pg_sleep</c>, <c>SLEEP</c>).</item>
/// </list>
/// Les mots sont cherchés hors des chaînes, des commentaires et des identifiants entre guillemets ou crochets : une colonne qui
/// porte un de ces noms s'écrit donc entre guillemets (<c>"lock"</c>) ou crochets (<c>[lock]</c>).
/// </summary>
public static partial class SqlQueryGuard
{
    private static readonly HashSet<string> ForbiddenWords = new(StringComparer.Ordinal)
    {
        // Écriture, structure, droits (la transaction les annule, on les refuse quand même pour un message clair).
        "insert", "update", "delete", "merge", "truncate", "create", "alter", "drop", "grant", "revoke", "deny", "into", "set",
        // Sortie de la transaction (SQL Server sans point-virgule).
        "commit", "rollback", "begin", "save", "tran", "transaction",
        // Exécution de code et de procédures, SQL dynamique.
        "exec", "execute", "declare", "call", "prepare", "deallocate",
        // SQL Server : autres serveurs, fichiers, administration, attente.
        "openrowset", "opendatasource", "openquery", "bulk", "backup", "restore", "dbcc", "shutdown", "kill", "reconfigure", "waitfor",
        "fn_xe_file_target_read_file", "fn_get_audit_file", "fn_trace_gettable", "fn_xe_telemetry_blob_target_read_file",
        // MySQL / MariaDB : fichiers du serveur, verrous, attente.
        "outfile", "dumpfile", "load_file", "sleep", "benchmark", "get_lock", "release_lock", "sys_exec", "sys_eval",
        // PostgreSQL : fichiers, autres serveurs, SQL dans une chaîne, administration, attente.
        "copy", "dblink", "dblink_exec", "dblink_connect", "dblink_send_query", "query_to_xml", "query_to_xmlschema",
        "query_to_xml_and_xmlschema", "pg_read_file", "pg_read_binary_file", "pg_ls_dir", "pg_stat_file", "pg_file_write",
        "pg_sleep", "pg_sleep_for", "pg_sleep_until", "pg_terminate_backend", "pg_cancel_backend", "pg_reload_conf",
        "pg_rotate_logfile", "pg_promote", "pg_logical_emit_message", "set_config",
        // Oracle : réseau et fichiers.
        "httpuritype", "dburitype",
    };

    private static readonly string[] ForbiddenPrefixes = ["xp_", "sp_", "lo_", "utl_", "dbms_"];

    /// <summary>Vérifie une requête de lecture et la renvoie nettoyée de son point-virgule final, ou lève une erreur permanente.</summary>
    public static string Check(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var trimmed = sql.Trim().TrimEnd(';').Trim();

        // Le texte est lu selon les règles de chacun des quatre moteurs (chaînes, identifiants, commentaires) : un mot visible
        // dans l'une des lectures est contrôlé. On ne peut donc pas le cacher dans une construction que la garde lirait comme une
        // chaîne et que le serveur lirait comme du code. Toutes les lectures sont faites quel que soit le connecteur (ODBC compris).
        foreach (var flavor in Enum.GetValues<SqlFlavor>())
        {
            var code = CodeOnly(trimmed, flavor, out var unc);
            if (unc)
            {
                throw Refused("un chemin réseau Windows (\\\\serveur\\partage) n'est pas autorisé dans une requête");
            }

            if (code.Contains(';', StringComparison.Ordinal))
            {
                throw new ConnectorException(ErrorKind.Permanent, "Une seule requête SELECT est autorisée.");
            }

            var words = WordPattern().Matches(code).Select(m => m.Value.ToLowerInvariant()).ToList();
            if (words.Count == 0 || words[0] is not ("select" or "with"))
            {
                throw Refused("une requête de lecture commence par SELECT ou WITH");
            }

            foreach (var w in words)
            {
                if (ForbiddenWords.Contains(w) || ForbiddenPrefixes.Any(p => w.StartsWith(p, StringComparison.Ordinal)))
                {
                    throw Refused($"« {w} » n'est pas autorisé dans une requête de lecture");
                }
            }

            if (FourPartName().IsMatch(code))
            {
                throw Refused("un nom en quatre parties (serveur lié) n'est pas autorisé");
            }
        }

        return trimmed;
    }

    private static ConnectorException Refused(string reason) => new(ErrorKind.Permanent, $"Requête refusée : {reason}.");

    /// <summary>
    /// Le texte de la requête où chaînes et identifiants délimités sont remplacés par un jeton neutre et les commentaires retirés,
    /// selon les règles du moteur <paramref name="flavor"/>. Une chaîne ou un commentaire non terminé couvre la fin du texte pour
    /// cette lecture (une autre lecture, celle du vrai moteur, voit le code s'il y en a). Un commentaire exécutable ou d'optimiseur
    /// (<c>/*! … */</c>, <c>/*+ … */</c>) est refusé. <paramref name="unc"/> signale une chaîne qui commence par
    /// deux barres obliques inverses ou deux barres obliques.
    /// </summary>
    internal static string CodeOnly(string sql, SqlFlavor flavor, out bool unc)
    {
        unc = false;
        var mysql = flavor == SqlFlavor.MySql;
        var sb = new StringBuilder(sql.Length);
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            var next = At(sql, i + 1);
            if (c == '-' && next == '-' && (!mysql || i + 2 >= sql.Length || char.IsWhiteSpace(sql[i + 2]) || char.IsControl(sql[i + 2])))
            {
                i = AfterLineEnd(sql, i);
                sb.Append(' ');
            }
            else if (mysql && c == '#')
            {
                i = AfterLineEnd(sql, i);
                sb.Append(' ');
            }
            else if (c == '/' && next == '*')
            {
                if (At(sql, i + 2) is '!' or '+')
                {
                    throw Refused("les commentaires exécutables ou d'optimiseur (/*! … */, /*+ … */) ne sont pas autorisés");
                }

                i = AfterBlockComment(sql, i, nested: flavor is SqlFlavor.PostgreSql or SqlFlavor.SqlServer);
                sb.Append(' ');
            }
            else if (flavor == SqlFlavor.Oracle && c is 'q' or 'Q' && next == '\'' && Prefix(sql, i, 'n') && At(sql, i + 2) is var open && open > ' ' && open != '\'')
            {
                // Oracle : q'[ … ]' et nq'[ … ]' — la chaîne se termine au délimiteur fermant suivi d'une apostrophe.
                var close = open switch { '[' => ']', '(' => ')', '{' => '}', '<' => '>', _ => open };
                var end = sql.IndexOf(close + "'", i + 3, StringComparison.Ordinal);
                end = end < 0 ? sql.Length : end;
                unc |= IsUnc(sql[(i + 3)..end]);
                sb.Append(" 's' ");
                i = Math.Min(sql.Length, end + 2);
            }
            else if (c == '\'' || (mysql && c == '"'))
            {
                // Chaîne. MySQL et la forme E'…' de PostgreSQL échappent par barre oblique inverse ; SQL Server et Oracle jamais.
                var backslash = mysql || (flavor == SqlFlavor.PostgreSql && i > 0 && sql[i - 1] is 'e' or 'E' && Prefix(sql, i - 1, null));
                var end = AfterQuoted(sql, i, c, backslash);
                unc |= IsUnc(sql[(i + 1)..Math.Max(i + 1, end - 1)]);
                sb.Append(" 's' ");
                i = end;
            }
            else if ((mysql && c == '`') || (!mysql && c == '"'))
            {
                i = AfterQuoted(sql, i, c, backslash: false);
                sb.Append(" q ");
            }
            else if (flavor == SqlFlavor.SqlServer && c == '[')
            {
                i = AfterQuoted(sql, i, ']', backslash: false);
                sb.Append(" q ");
            }
            else if (flavor == SqlFlavor.PostgreSql && c == '$' && Prefix(sql, i, null) && DollarTag(sql, i) is { } tag)
            {
                var close = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                close = close < 0 ? sql.Length : close;
                unc |= IsUnc(sql[(i + tag.Length)..close]);
                sb.Append(" 's' ");
                i = Math.Min(sql.Length, close + tag.Length);
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }

        return sb.ToString();
    }

    private static char At(string s, int i) => i < s.Length ? s[i] : '\0';

    private static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' or '#' or '@';

    /// <summary>
    /// Vrai si le caractère en <paramref name="i"/> commence un mot, éventuellement précédé de la lettre <paramref name="allowed"/>
    /// en début de mot (le « n » de nq'…').
    /// </summary>
    private static bool Prefix(string s, int i, char? allowed)
    {
        if (i == 0 || !IsWordChar(s[i - 1]))
        {
            return true;
        }

        return allowed is { } a && char.ToLowerInvariant(s[i - 1]) == a && (i < 2 || !IsWordChar(s[i - 2]));
    }

    private static bool IsUnc(string literal) =>
        literal.StartsWith("\\\\", StringComparison.Ordinal) || literal.StartsWith("//", StringComparison.Ordinal);

    private static int AfterLineEnd(string s, int from)
    {
        var at = s.IndexOf('\n', from);
        return at < 0 ? s.Length : at + 1;
    }

    /// <summary>Fin d'un commentaire /* … */ : imbriqué en PostgreSQL et SQL Server, pas en MySQL.</summary>
    private static int AfterBlockComment(string s, int start, bool nested)
    {
        var depth = 0;
        for (var i = start; i < s.Length - 1; i++)
        {
            if (s[i] == '/' && s[i + 1] == '*' && (nested || depth == 0))
            {
                depth++;
                i++;
            }
            else if (s[i] == '*' && s[i + 1] == '/')
            {
                depth--;
                i++;
                if (depth == 0)
                {
                    return i + 1;
                }
            }
        }

        return s.Length; // non terminé : le reste est un commentaire pour ce moteur ; le serveur refusera la requête
    }

    /// <summary>Saute une chaîne ou un identifiant délimité ; le délimiteur doublé vaut un caractère. Renvoie l'index après la fermeture.</summary>
    private static int AfterQuoted(string s, int start, char close, bool backslash)
    {
        for (var i = start + 1; i < s.Length; i++)
        {
            if (backslash && s[i] == '\\')
            {
                i++;
                continue;
            }

            if (s[i] == close)
            {
                if (i + 1 < s.Length && s[i + 1] == close)
                {
                    i++;
                    continue;
                }

                return i + 1;
            }
        }

        return s.Length; // non terminé : idem
    }

    /// <summary>Délimiteur de chaîne PostgreSQL « $étiquette$ » commençant à <paramref name="i"/>, ou null.</summary>
    private static string? DollarTag(string s, int i)
    {
        var j = i + 1;
        while (j < s.Length && (char.IsAsciiLetterOrDigit(s[j]) || s[j] == '_'))
        {
            j++;
        }

        return j < s.Length && s[j] == '$' && (j == i + 1 || !char.IsAsciiDigit(s[i + 1])) ? s[i..(j + 1)] : null;
    }

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_$#@]*", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"[A-Za-z0-9_]+\s*\.\s*[A-Za-z0-9_]*\s*\.\s*[A-Za-z0-9_]*\s*\.\s*[A-Za-z0-9_]+", RegexOptions.CultureInvariant)]
    private static partial Regex FourPartName();
}

/// <summary>Règles lexicales d'un moteur : chaînes, identifiants délimités, commentaires.</summary>
public enum SqlFlavor
{
    MySql,
    PostgreSql,
    SqlServer,
    Oracle,
}
