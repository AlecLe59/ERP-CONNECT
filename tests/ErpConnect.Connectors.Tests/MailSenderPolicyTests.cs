using ErpConnect.Connectors.Sdk;
using MimeKit;

namespace ErpConnect.Connectors.Tests;

/// <summary>
/// Red team : un courriel dont l'expéditeur est usurpé ne doit jamais faire entrer de données. Tests sans serveur, sur les
/// formats réels d'en-têtes Authentication-Results (Gmail, Microsoft 365) et sur les pièges connus.
/// </summary>
public class MailSenderPolicyTests
{
    private static ConnectorSettings Settings(params (string Key, string? Value)[] values) =>
        new(values.ToDictionary(v => v.Key, v => v.Value));

    private static HeaderList Headers(string from, params string[] authenticationResults)
    {
        var headers = new HeaderList();
        foreach (var ar in authenticationResults)
        {
            headers.Add(HeaderId.AuthenticationResults, ar); // le premier ajouté est le plus haut
        }

        headers.Add(HeaderId.From, from);
        return headers;
    }

    [Fact]
    public void Gmail_and_microsoft365_verdicts_are_understood()
    {
        var gmail = AuthenticationResultsHeader.Parse(
            "mx.google.com;\r\n       dkim=pass header.i=@fournisseur.fr header.s=s1 header.b=abc;\r\n       spf=pass (google.com: domain of x@fournisseur.fr designates 1.2.3.4 as permitted sender) smtp.mailfrom=x@fournisseur.fr;\r\n       dmarc=pass (p=NONE sp=NONE dis=NONE) header.from=fournisseur.fr");
        gmail.ServId.ShouldBe("mx.google.com");
        gmail.Results.Select(r => (r.Method, r.Result)).ShouldBe([("dkim", "pass"), ("spf", "pass"), ("dmarc", "pass")]);
        gmail.Results[2].Properties["header.from"].ShouldBe("fournisseur.fr");

        // Microsoft 365 omet l'identifiant du serveur.
        var m365 = AuthenticationResultsHeader.Parse(
            "spf=pass (sender IP is 40.107.1.1) smtp.mailfrom=fournisseur.fr; dkim=pass (signature was verified) header.d=fournisseur.fr;dmarc=pass action=none header.from=fournisseur.fr;compauth=pass reason=100");
        m365.ServId.ShouldBeNull();
        m365.Results.Single(r => r.Method == "dmarc").Properties["header.from"].ShouldBe("fournisseur.fr");

        AuthenticationResultsHeader.Parse("mx.test; none").Results.ShouldBeEmpty();
        AuthenticationResultsHeader.Parse(null).Results.ShouldBeEmpty();
    }

    [Fact]
    public void Authenticated_sender_is_accepted_by_default()
    {
        var policy = MailSenderPolicy.Create(Settings());
        policy.Reject(Headers("Fournisseur <factures@fournisseur.fr>", "mx.google.com; dmarc=pass header.from=fournisseur.fr")).ShouldBeNull();
        policy.Reject(Headers("factures@fournisseur.fr", "mx.google.com; DMARC=PASS header.from=FOURNISSEUR.FR")).ShouldBeNull();
    }

    [Theory]
    [InlineData("aucun verdict")]
    [InlineData("mx.google.com; dmarc=fail header.from=fournisseur.fr")]
    [InlineData("mx.google.com; dmarc=none header.from=fournisseur.fr")]
    [InlineData("mx.google.com; dmarc=pass header.from=pirate.example")] // domaine certifié différent de l'adresse affichée
    [InlineData("mx.google.com; dmarc=pass")] // sans domaine certifié
    [InlineData("mx.google.com; dkim=pass header.d=fournisseur.fr; spf=pass smtp.mailfrom=fournisseur.fr")] // DKIM seul ne suffit pas
    [InlineData("mx.google.com; dmarc=fail (dmarc=pass header.from=fournisseur.fr) header.from=fournisseur.fr")] // leurre dans un commentaire
    [InlineData("mx.google.com; x=\"; dmarc=pass header.from=fournisseur.fr\"")] // leurre dans une chaîne
    public void Spoofed_or_unverified_sender_is_refused(string verdict)
    {
        var policy = MailSenderPolicy.Create(Settings());
        var headers = verdict == "aucun verdict" ? Headers("factures@fournisseur.fr") : Headers("factures@fournisseur.fr", verdict);
        policy.Reject(headers).ShouldNotBeNull();
    }

    [Fact]
    public void Only_the_topmost_verdict_counts()
    {
        // L'usurpateur ajoute lui-même un faux « pass » : il se retrouve sous le verdict du serveur de réception.
        var policy = MailSenderPolicy.Create(Settings());
        policy.Reject(Headers("factures@fournisseur.fr",
            "mx.google.com; dmarc=fail header.from=fournisseur.fr",
            "mx.google.com; dmarc=pass header.from=fournisseur.fr")).ShouldNotBeNull();
    }

    [Fact]
    public void Missing_multiple_or_unreadable_sender_is_refused()
    {
        var policy = MailSenderPolicy.Create(Settings(("senderCheck", "none")));
        policy.Reject(new HeaderList()).ShouldNotBeNull();
        policy.Reject(Headers("a@fournisseur.fr, b@fournisseur.fr")).ShouldNotBeNull();
        policy.Reject(Headers("pas une adresse")).ShouldNotBeNull();
        var two = Headers("a@fournisseur.fr");
        two.Add(HeaderId.From, "b@fournisseur.fr");
        policy.Reject(two).ShouldNotBeNull();
    }

    [Fact]
    public void Expected_server_and_trusted_senders_are_enforced()
    {
        var pass = "mx.google.com; dmarc=pass header.from=fournisseur.fr";
        var server = MailSenderPolicy.Create(Settings(("authServId", "mx.google.com")));
        server.Reject(Headers("factures@fournisseur.fr", pass)).ShouldBeNull();
        server.Reject(Headers("factures@fournisseur.fr", "relais.pirate.example; dmarc=pass header.from=fournisseur.fr")).ShouldNotBeNull();
        server.Reject(Headers("factures@fournisseur.fr", "dmarc=pass header.from=fournisseur.fr")).ShouldNotBeNull();

        var listed = MailSenderPolicy.Create(Settings(("trustedSenders", "factures@fournisseur.fr, Releves <releves@banque.fr>")));
        listed.Reject(Headers("FACTURES@fournisseur.fr", pass)).ShouldBeNull();
        listed.Reject(Headers("autre@fournisseur.fr", pass)).ShouldNotBeNull(); // même domaine authentifié, adresse non autorisée
    }

    [Fact]
    public void Disabling_the_check_is_explicit_and_settings_are_validated()
    {
        MailSenderPolicy.Create(Settings(("senderCheck", "none"))).Reject(Headers("qui@importe.example")).ShouldBeNull();
        Should.Throw<ConnectorException>(() => MailSenderPolicy.Create(Settings(("senderCheck", "aucun"))));
        Should.Throw<ConnectorException>(() => MailSenderPolicy.Create(Settings(("trustedSenders", "sans-arobase"))));
    }
}
