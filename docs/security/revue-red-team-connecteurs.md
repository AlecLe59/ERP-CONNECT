# Revue red team des connecteurs – bases de données, API web, e-mail (14/12/2026)

> Revue interne faite par l'équipe de développement en se plaçant du côté d'un attaquant, **pas un audit indépendant ni un
> test d'intrusion**. Chaque faille corrigée renvoie aux tests qui la reproduisent. Environnement : CI Linux (vrais serveurs
> PostgreSQL, SQL Server, MySQL, Oracle, ODBC, GreenMail) et CI Windows ; rien n'est vérifié sur une machine Windows réelle.

## Attaquants considérés

| Attaquant | Ce qu'il contrôle |
| --- | --- |
| Expéditeur extérieur | Le contenu et l'adresse affichée d'un courriel envoyé à la boîte lue par un flux |
| API ou service web piégé ou défaillant | Les réponses HTTP (taille, contenu, liens) |
| Concepteur de flux malveillant ou compromis | Les connexions et les requêtes (`connections.edit`, `flows.edit`), mais pas les identifiants déjà enregistrés |
| Ligne de données piégée | Les valeurs lues d'une source et réécrites vers une cible |

## Failles et corrections

| # | Gravité | Faille | Correction | Tests |
| --- | --- | --- | --- | --- |
| 1 | Élevée | IMAP : expéditeur filtré par « contient », adresse falsifiable ; un faux fichier fournisseur entrait dans l'ERP | Verdict DMARC du serveur de réception exigé par défaut (`senderCheck`), en-tête le plus haut seulement, domaine de l'adresse « De » ; liste d'expéditeurs et serveur certificateur facultatifs ; contrôle refait à l'ouverture de chaque pièce jointe | `MailSenderPolicyTests` (formats Gmail et Microsoft 365, 8 pièges), `MailConnectorTests.Imap_ignores_attachments_from_spoofed_senders`, `Imap_trusted_senders_restrict_even_authenticated_mail` |
| 2 | Élevée | SQL : seule la présence d'un point-virgule était contrôlée. Effets hors de la transaction annulée : `xp_dirtree`/`OPENROWSET` (empreinte NTLM, exfiltration), `INTO OUTFILE`, `dblink`, `UTL_HTTP` ; sous SQL Server, `SELECT 1 COMMIT INSERT …` sans point-virgule validait l'écriture | `SqlQueryGuard` : liste de mots et préfixes refusés hors chaînes, commentaires et identifiants, texte lu selon les règles des quatre moteurs, chemins UNC et noms en quatre parties refusés ; option `queries=deny` | `SqlQueryGuardTests` (10 lectures légitimes, 31 attaques, 11 ruses lexicales), `Reading_can_never_modify_the_database` sur les vrais serveurs |
| 3 | Moyenne | REST : la limite de 64 Mo ne regardait que `Content-Length` ; une réponse « chunked » sans fin remplissait la mémoire. Jeton OAuth2 et SOAP sans limite | `BoundedReadStream` : 64 Mio par page, 256 Mio par appel SOAP, 4 Mio par faute, 1 Mio par jeton ; jeton lu en flux | `RestRedTeamTests.An_endless_page…`, `An_endless_oauth2_token…`, `The_bounded_stream…` |
| 4 | Moyenne | ODBC : `DBQ=\\serveur\partage` faisait s'authentifier le compte du service auprès d'un serveur choisi ; secrets acceptés sous d'autres noms que `PWD` ; `SAVEFILE` ; pilote donné par un chemin de bibliothèque | Refus de ces formes ; chemins réseau autorisables (`allowNetworkPaths`) pour un serveur de confiance | `SqlRedTeamTests.Hostile_odbc_connection_strings_are_refused`, `A_network_path_can_be_allowed…` |
| 5 | Moyenne | Oracle : TLS sans vérification du nom du serveur ; « accepter un certificat non vérifié » affiché mais ignoré | `SSL_SERVER_DN_MATCH=TRUE` en TLS ; combinaison impossible refusée | `SqlRedTeamTests.Oracle_tls…` (texte de connexion ; TLS Oracle réel non testé) |
| 6 | Faible | REST en écriture : `{code}` = `..` remontait d'un niveau (`PUT /clients/..` = `PUT /`) | « . », « .. » et vide refusés pour la ligne seule | `RestRedTeamTests.A_path_value_cannot_climb_the_url` |
| 7 | Faible | IMAP : pièce jointe de taille illimitée dans le dossier temporaire du service | `maxAttachmentMb` (100 par défaut), vérifié avant téléchargement | `MailConnectorTests.Imap_skips_attachments_above_the_size_limit` |

## Non modifié, risque accepté

| # | Constat | Raison |
| --- | --- | --- |
| 8 | Les messages d'erreur des serveurs (contrainte violée, faute SOAP) sont recopiés dans les rejets | Déjà tronqués (300 caractères REST, 500 SQL). Les rejets contiennent les données de la ligne par conception (phase 3) et restent dans `runs.db`, sur la machine du client |

## Limites qui demeurent

- **Le compte de base en lecture seule reste la vraie barrière.** La garde SQL ferme les chemins connus ; une fonction ajoutée
  par l'éditeur d'un ERP (procédure stockée appelée dans un `SELECT`) peut faire n'importe quoi avec les droits du compte.
- **DMARC dépend du domaine de l'expéditeur.** Sans politique DMARC publiée, le courriel est refusé ; l'administrateur peut
  alors désactiver le contrôle en connaissance de cause. Les formats d'en-têtes de Microsoft 365 et Gmail sont repris de leur
  documentation et d'exemples publics : aucun courriel réel de ces fournisseurs n'a été lu.
- **Le concepteur peut modifier une connexion** (`connections.edit`) et donc désactiver `senderCheck` ou passer `queries=allow`.
  Réserver ces réglages à l'administrateur demande une permission distincte : proposé pour la phase 9 (permissions du contrôle).
- **Windows réel** : authentification Windows SQL Server, pilotes ODBC Windows, magasin de certificats, TLS Oracle non testés.
