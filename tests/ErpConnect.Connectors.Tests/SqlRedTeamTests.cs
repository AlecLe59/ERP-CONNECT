using ErpConnect.Connectors.Sdk;
using ErpConnect.Connectors.Sql;

namespace ErpConnect.Connectors.Tests;

/// <summary>Red team des connexions de base de données : chaîne ODBC piégée, TLS Oracle trompeur. Tests sans serveur.</summary>
public class SqlRedTeamTests
{
    private static ConnectorSettings Odbc(string connectionString, bool networkPaths = false) => new(
        new Dictionary<string, string?> { ["connectionString"] = connectionString, ["allowNetworkPaths"] = networkPaths ? "true" : "false" });

    [Theory]
    // Base sur un partage réseau : le service s'authentifie auprès du serveur choisi (empreinte NTLM du compte machine).
    [InlineData("Driver={Microsoft Access Driver (*.mdb, *.accdb)};DBQ=\\\\pirate\\partage\\base.mdb")]
    [InlineData("FILEDSN=\\\\pirate\\partage\\source.dsn")]
    [InlineData("Driver={X};Database=//pirate/partage/base")]
    // Secret en clair sous un autre nom que PWD.
    [InlineData("Driver={X};Server=h;Password=secret")]
    [InlineData("Driver={X};Server=h;passwd=secret")]
    [InlineData("Driver={X};Server=h;Token=secret")]
    // Écriture d'un fichier, chargement d'une bibliothèque arbitraire.
    [InlineData("Driver={X};Server=h;SAVEFILE=C:\\temp\\x.dsn")]
    [InlineData("Driver={C:\\Users\\Public\\pilote.dll};Server=h")]
    [InlineData("Driver=/tmp/libpirate.so;Server=h")]
    public void Hostile_odbc_connection_strings_are_refused(string connectionString) =>
        Should.Throw<ConnectorException>(() => new OdbcDialect().CreateConnection(Odbc(connectionString))).Kind.ShouldBe(ErrorKind.Permanent);

    [Fact]
    public void A_network_path_can_be_allowed_explicitly_for_a_trusted_server()
    {
        var cs = "Driver={Microsoft Access Driver (*.mdb, *.accdb)};DBQ=\\\\serveur-compta\\sage\\base.mdb";
        Should.Throw<ConnectorException>(() => new OdbcDialect().CreateConnection(Odbc(cs)));
        Should.NotThrow(() => new OdbcDialect().CreateConnection(Odbc(cs, networkPaths: true)).Dispose());
        Should.NotThrow(() => new OdbcDialect().CreateConnection(Odbc("Driver={PostgreSQL Unicode};Server=127.0.0.1;Database=erp")).Dispose());
    }

    [Fact]
    public void Oracle_tls_checks_the_server_name_and_refuses_a_setting_it_cannot_honour()
    {
        ConnectorSettings Settings(string tls, string trust) => new(
            new Dictionary<string, string?> { ["host"] = "oracle.client.fr", ["database"] = "ERP", ["username"] = "u", ["tls"] = tls, ["trustServerCertificate"] = trust },
            new Dictionary<string, string> { ["password"] = "p" });

        new OracleDialect().CreateConnection(Settings("require", "false")).ConnectionString.ShouldContain("SSL_SERVER_DN_MATCH=TRUE");
        new OracleDialect().CreateConnection(Settings("disable", "false")).ConnectionString.ShouldNotContain("SSL_SERVER_DN_MATCH");
        Should.Throw<ConnectorException>(() => new OracleDialect().CreateConnection(Settings("require", "true"))).Message.ShouldContain("Oracle");
    }
}
