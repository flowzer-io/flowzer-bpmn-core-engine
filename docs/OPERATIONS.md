# Betriebs- und Deployment-Basis

**Stand:** 8. September 2026 (Aufgabenabschluss aktualisiert)

Dieses Dokument beschreibt den realistischen Betriebsrahmen des laufenden M0-BFF-Slices: lokale Starts, Health-Signale, einfache Diagnose-Endpunkte, Compose-Setup und sinnvolle Prüfpfade. Bis der zugehörige PR nach `main` gemergt und abgenommen ist, ist dies kein Produktionsabschluss.

> Wichtig: Das ist **noch keine produktionsfertige Deployment-Story**. Ziel dieses Pakets ist ein reproduzierbarer, dokumentierter Start- und Prüfpfad für API und Frontend.

## Sichere Defaults der Installationsvorlagen (September-Review)

`compose.runtime.yml` und `compose.coolify.yaml` setzen auch bei leeren oder fehlenden
Umgebungswerten `flowzer-access` als Zugangsrolle sowie getrennt `flowzer-modeler`,
`flowzer-operator` und `flowzer-worker`. Ein gültiges Token allein reicht damit nicht
für Fachzugriff, Modellierung, Diagnose oder Worker-Aktionen. Die Werte können über
`FLOWZER_AUTH_REQUIRED_ROLE` und `FLOWZER_AUTH_ROLE_MODELER`/`OPERATOR`/`WORKER`
ausdrücklich auf installationsspezifische **nichtleere** Rollen abgebildet werden.

**Upgradehinweis:** Vor einem späteren Deployment die entsprechenden Rollen im IdP
zuordnen oder bestehende Rollennamen konfigurieren. Personen benötigen die Zugangsrolle
und nur ihre fachlich erforderlichen Zusatzrollen; technische Worker erhalten keine
Modeler-/Operatorrechte. Leere Umgebungswerte schalten diese Compose-Grenzen nicht ab.
Die historische rollenlose API-Konfiguration außerhalb dieser Vorlagen bleibt ein
Kompatibilitätspfad, keine Produktionsfreigabe: Sie verlangt ausdrücklich
`Authentication__JwtBearer__LegacyPermissiveRoles=true`, sonst startet die API nicht. `Authentication=None` ist weiterhin
nur für ausdrücklich lokalen Entwicklungsbetrieb gedacht.

KI-Datenfluss und Ausführung besitzen getrennte Opt-ins in beiden Vorlagen:
`FLOWZER_AI_ALLOW_CLOUD_PROVIDERS`, `FLOWZER_AI_ALLOW_LOCAL_ENDPOINTS` und
`FLOWZER_AI_EXECUTION_ENABLED` sind standardmäßig `false`. Das Aktivieren einer
Verbindung allein startet den Executor nicht. KI-Rollen und Provider-Secrets müssen
zusätzlich richtig zugeordnet bzw. zur Laufzeit injiziert sein. Es wird kein Secret
in der Vorlage gespeichert. Diese Dokumentation aktiviert keinen laufenden Dienst.

Die sicheren Defaults, leere Werte, explizite Rollennamen und KI-Opt-ins werden ohne
Daemonzugriff durch `node --test tests/ui-smoke/runtime-config.test.mjs` mit dem echten
Compose-Konfigurationsparser geprüft. Dabei werden weder `.env` noch produktive
Umgebungswerte übernommen. Die Browser-API-Wurzeladresse `/` bleibt unterstützt.

## Enthaltene Bausteine

- dokumentierte Health-Endpunkte der Web-API
- dokumentierter Operations-/Diagnose-Endpunkt der Web-API
- lokaler Startpfad per `dotnet run`
- lokaler Startpfad per Docker Compose
- runtime-nahe Release-Container für API + Frontend + Gateway
- kleine Shell-Skripte zum Starten, Stoppen und Prüfen des lokalen Stacks
- definierter Storage-Pfad für dateibasierte Persistenz
- kleine Metrics-/Tracing-Grundlage über `Meter` und `ActivitySource`
- optionale OpenTelemetry-Exporter für Console und OTLP
- optionaler Prometheus-Scrape-Endpunkt, ausschließlich für das Containernetz

## Authentifizierung (BFF und externe Bearer-Clients)

`src/WebApiEngine/appsettings.json` bleibt bewusst mit `Authentication:Scheme=None`
ein sicherer Entwicklungs-/Testdefault. Die produktiven Compose-Stacks setzen dagegen
explizit `Authentication__Scheme=Bff`. `JwtBearer` bleibt ein kompatibler Modus für
direkte/externe API-Clients; `None` ist nur für lokale Development-/CI-Prüfungen
vorgesehen und kein Produktionspfad.

| Schlüssel | Bedeutung |
|---|---|
| `Authentication__Scheme` | `Bff` für die Browser-Konsole in Runtime/Produktion; `JwtBearer` für direkte Bearer-Clients; `None` nur lokal |
| `Authentication__JwtBearer__Authority` | OIDC-Issuer für Bearer-Prüfung **und** den serverseitigen OIDC-Code-Flow |
| `Authentication__JwtBearer__Audience` | erwartete API-Audience; validiert externe Bearer und das im Code-Flow erhaltene Access-Token |
| `Authentication__JwtBearer__RequireHttpsMetadata` | Default `true`; nur für einen lokalen IdP ohne TLS auf `false` |
| `Authentication__Bff__ClientId` | Client-ID eines **vertraulichen** OIDC-Clients |
| `Authentication__Bff__ClientSecret` | ausschließlich beim API-Start aus dem Secret-Store injiziert; nie in JSON, `.env`, Logs, Browser oder Konsolen-Container |
| `Authentication__Bff__Scopes__0` bis `__2` | zusätzliche OIDC-Scopes neben `openid profile email`; etwa der API-Scope bei Entra. Ein Keycloak-Audience-Mapper kann ohne zusätzlichen Scope auskommen |
| `Authentication__Bff__DataProtectionKeysPath` | persistenter, ausschließlich für den API-Container beschreibbarer Keyring; Pflicht im BFF-Modus |
| `Authentication__Bff__ProviderLogout` | Default `false`. `true` beendet bei der Abmeldung auch die Sitzung beim Identity Provider (RP-initiated Logout); setzt die dort registrierte Post-Logout-Redirect-URI und eine von der BFF-Client-ID verschiedene API-Audience voraus, siehe [Abmeldung und Provider-Logout](#abmeldung-und-provider-logout). Compose-Alias `FLOWZER_BFF_PROVIDER_LOGOUT` |
| `Authentication__Bff__PostLogoutPath` | Default `/`. Lokaler absoluter Pfad, auf den der Identity Provider nach der Abmeldung zurückleitet; ein Schema, ein Host oder `//` verhindern den Start. Compose-Alias `FLOWZER_BFF_POST_LOGOUT_PATH` |
| `ForwardedHeaders__KnownNetworks__0` | Netz des Reverse Proxy in CIDR-Schreibweise, z. B. `10.0.0.0/8`. Ohne Angabe werden Weiterleitungsheader ignoriert und alle anonymen Aufrufer teilen sich hinter dem Proxy ein Kontingent |
| `ForwardedHeaders__KnownProxies__0` | einzelne Proxy-Adresse, alternativ zum Netz |
| `ForwardedHeaders__ForwardLimit` | Zahl der vollständig vertrauenswürdigen Proxy-Stufen; Default `1`, im mitgelieferten Containerpfad `3` für TLS-Proxy, Gateway und Konsolen-nginx |
| `RateLimiting__Enabled` | Default `true`; Kontingent je Aufrufer. Health-Endpunkte sind ausgenommen |
| `RateLimiting__PermitLimit` / `RateLimiting__WindowSeconds` | Default 300 Anfragen je 60 Sekunden. Gezählt wird je angemeldeter Person; ohne Anmeldung je Adresse, die nur mit gesetztem `ForwardedHeaders` hinter einem Proxy stimmt |
| `Limits__MaxUploadBytes` | Default 8 MiB, abgestimmt auf `client_max_body_size` des mitgelieferten Gateways; darüber antwortet die API 413 |
| `Authentication__JwtBearer__Roles__Modeler` | Pflicht bei `JwtBearer`/`Bff`; Rolle für das Anlegen, Ändern und Veröffentlichen von Definitionen und Formularen. Leer nur mit `LegacyPermissiveRoles=true` zulässig (dann für alle Zugelassenen offen), sonst startet die API nicht |
| `Authentication__JwtBearer__Roles__Worker` | Pflicht bei `JwtBearer`/`Bff`; Rolle für die Worker-Endpunkte unter `/job`, mit denen externe Worker Service-Tasks abholen. Leer nur mit `LegacyPermissiveRoles=true` zulässig (dann für alle Zugelassenen offen), sonst startet die API nicht |
| `Authentication__JwtBearer__Roles__Operator` | Pflicht bei `JwtBearer`/`Bff`; Rolle für Diagnose, Instanzabbruch, Instanzmigration und die Sicht auf alle Aufgaben. Leer nur mit `LegacyPermissiveRoles=true` zulässig (dann für alle Zugelassenen offen), sonst startet die API nicht |
| `Authentication__JwtBearer__Roles__AiConnectionUser` | Rolle zum Lesen/Verwenden sicherer KI-Verbindungsmetadaten; bei leerem Wert fuer diese neue Faehigkeit fail-closed |
| `Authentication__JwtBearer__Roles__AiConnectionManager` | getrennte Rolle zur Administration von Ziel und Secret-Referenz; bei leerem Wert fail-closed |
| `Authentication__JwtBearer__RequiredRole` | Pflicht bei `JwtBearer`/`Bff`; Zugangsrolle für jeden Fachendpunkt. Erfüllt durch eine Keycloak-Clientrolle unter `resource_access.<Audience>.roles` oder eine Entra-App-Rolle im Claim `roles`; ohne die Rolle antwortet die API 403. Leer nur mit `LegacyPermissiveRoles=true` zulässig (dann genügt jede Anmeldung), sonst startet die API nicht |
| `Authentication__JwtBearer__LegacyPermissiveRoles` | Default `false`. Nur für Bestandsinstallationen: `true` erlaubt leere Werte bei `RequiredRole`, `Roles__Modeler`, `Roles__Operator` und `Roles__Worker`; jede angemeldete Person erhält dann die jeweilige Fähigkeit. Ohne den Schalter bricht der Start mit einer Meldung ab, die alle fehlenden Schlüssel nennt. Die KI-Rollen bleiben davon unberührt fail-closed |

### Dienstgrenzen bei Coolify-Compose

Coolify kann jedem Dienst dieselbe generierte `env_file` hinzufügen. Zudem
ersetzt sein Parser leere `environment`-Werte durch gespeicherte Werte und
injiziert referenzierte Interpolationsvariablen zusätzlich in den jeweiligen
Dienst. Leerwerte sind deshalb **keine** sichere Maskierung.

`compose.coolify.yaml` setzt über `flowzer-secret-isolation` nicht leere,
eindeutig nicht geheime Platzhalter. Nur Aliase, die ein Dienst tatsächlich
referenziert, darf Coolify durch benötigte Werte ersetzen: Migrationszugang
im Migrationsdienst, Laufzeitzugang und BFF-/Verzeichnis-Secret in der API.
Die Konsole erhält ausschließlich Platzhalter, keine dieser Secrets.

Bei neuen Secret-Variablen den Anker und den Test in
`tests/ui-smoke/runtime-config.test.mjs` erweitern. Der Test bildet die beiden
relevanten Parser-Schritte sowie die gemeinsame `env_file` mit synthetischen
Werten nach und prüft die echte Compose-Interpolation. Dies ist kein
vollständiger Coolify-Integrationstest. Nach Deployments dieselben Dienstgrenzen
am Zielsystem über Präsenz-/Gleichheitsprüfungen verifizieren, niemals
`docker inspect` oder generierte Compose-Dateien ungefiltert in Logs ausgeben.

### BFF-Vertrag

Bei Keycloak muss der BFF-Client den Default-Client-Scope `basic` (mit aktivem
`sub`-Mapper für Access-Tokens) neben `profile`, `email` und `roles` behalten.
Andernfalls fehlt die stabile Benutzerkennung im Access-Token und die notwendige
Subjektbindung zwischen ID- und Access-Token lehnt den Login ab. Eine erfolgreiche
Weiterleitung zur Anmeldeseite allein ist deshalb keine vollständige BFF-Abnahme;
der Rücksprung bis zum angemeldeten Dashboard muss ebenfalls geprüft werden.

Die Konsole dedupliziert React und React Query auch für lokale `file:`-Pakete.
`npm --prefix src/FlowzerConsole run build` und anschließend
`npm --prefix tests/ui-smoke run test:production` prüfen das echte Bundle mit
synthetischen BFF-Sitzungen. Dieser Test ergänzt die Dev-Smokes, ersetzt aber
keinen vollständigen Login gegen den installierten Identity Provider.

Bei `Bff` startet der Browser über `GET /bff/login?returnTo=/…` den serverseitigen
Authorization-Code-Flow mit PKCE. Die Callback-URI des vertraulichen Clients lautet
`https://<flowzer-host>/bff/signin-oidc`. Der BFF speichert keine Tokens im
Browser und setzt stattdessen `__Host-Flowzer-Session` (HttpOnly, Secure,
SameSite=Lax, `Path=/`). Der Antiforgery-Cookie `__Host-Flowzer-Csrf` ist ebenfalls
HttpOnly und Secure, mit SameSite=Strict. Beide `__Host-`-Cookies verlangen HTTPS,
einen Host ohne `Domain`-Attribut und `Path=/`; eine reine HTTP-URL ist folglich
kein funktionaler BFF-Testpfad.

### Abmeldung und Provider-Logout

`POST /bff/logout` ist CSRF-geschützt und beendet immer die Flowzer-Sitzung: Das Cookie
wird gelöscht, das serverseitige Ticket entfernt. Was danach mit der SSO-Sitzung beim
Identity Provider geschieht, entscheidet `Authentication__Bff__ProviderLogout`:

- **`false` (Default):** Antwort `204`. Die SSO-Sitzung beim Identity Provider bleibt
  bestehen; eine erneute Anmeldung kommt ohne Anmeldeformular zurück.
- **`true`:** Antwort `200` mit der Abmeldeadresse des Providers, die Parameter
  URL-kodiert, etwa für Keycloak mit dem Default-Pfad `/`:
  `{ "redirectTo": "https://<keycloak-host>/realms/<realm>/protocol/openid-connect/logout?id_token_hint=eyJ…&post_logout_redirect_uri=https%3A%2F%2F<flowzer-host>%2F&client_id=<ClientId>" }`
  (RP-initiated Logout nach OpenID Connect RP-Initiated Logout 1.0). Die Konsole beendet
  ihre lokale Sitzung und navigiert den Browser zu dieser Adresse; der Provider beendet
  die SSO-Sitzung und leitet auf `https://<flowzer-host><PostLogoutPath>` zurück. Die
  Konsole folgt nur einer absoluten HTTPS-Adresse, sonst bleibt es bei der lokalen
  Abmeldung.

Für `id_token_hint` hält der BFF bei aktivem Schalter das ID-Token der Anmeldung
serverseitig im Ticket neben dem Refresh-Token (nur im Arbeitsspeicher, nie im Cookie und
nie in den Protokollen von Flowzer). Liefert ein Refresh ein neues ID-Token für dieselbe
Anmeldung (gleiche `iss`, `aud` und `sub`), ersetzt es das alte; ein abweichendes wird
verworfen. Das ID-Token verlässt Flowzer nur in der Abmeldeadresse. Weil diese Adresse eine
Browsernavigation ist, landet es dort im Browserverlauf und in den Zugriffsprotokollen des
Identity Providers (und eines vorgeschalteten Proxys); „nie in Logs“ gilt nur für Flowzer
selbst.

Das ID-Token ist für den BFF-Client ausgestellt. Die Bearer-Prüfung der API unterscheidet
ID- und Access-Token nicht, sie lehnt ein ID-Token nur wegen der fremden Audience ab. Mit
`ProviderLogout=true` startet die API deshalb nicht, wenn
`Authentication__JwtBearer__Audience` gleich `Authentication__Bff__ClientId` oder gleich
`api://<ClientId>` ist (etwa bei einer gemeinsamen Entra-App-Registrierung für API und
BFF); `--check-config` meldet das als Fehler im Bereich Authentifizierung. Abhilfe ist eine
eigene API-Audience oder der Verzicht auf den Provider-Logout.

Der Provider-Logout ist Best Effort, die lokale Abmeldung gilt in jedem Fall:

- Nennt die Discovery keinen `end_session_endpoint`, antwortet der BFF `204`.
- Sind die OIDC-Metadaten nicht ladbar, antwortet er ebenfalls `204` und protokolliert
  eine Warnung mit dem Ausnahmetyp, ohne Providerantwort und ohne Tokenwerte.
- Hat eine Sitzung kein ID-Token (angemeldet vor dem Einschalten oder vor dem Update),
  fehlt `id_token_hint`. `client_id` und `post_logout_redirect_uri` genügen; Keycloak
  fragt dann auf einer Bestätigungsseite nach, bevor es abmeldet und zurückleitet.

Origin und Schema der Post-Logout-URI stammen wie die Callback-URI aus der Anfrage und
stimmen hinter dem TLS-Proxy nur mit korrekt ausgewerteten Forwarded-Headern.

**Voraussetzung im Identity Provider**, bevor der Schalter gesetzt wird:

- **Keycloak:** Am BFF-Client unter *Valid post logout redirect URIs* (Client-Attribut
  `post.logout.redirect.uris`) die Adresse `https://<flowzer-host>/` eintragen, bei
  abweichendem `PostLogoutPath` entsprechend `https://<flowzer-host><PostLogoutPath>`.
  Der Platzhalter `+` genügt nicht, weil er die Redirect-URIs übernimmt und
  `/bff/signin-oidc` nicht auf `/` passt. *Front channel logout* ist dafür nicht nötig.
  Fehlt der Eintrag, zeigt Keycloak statt der Abmeldung eine Fehlerseite
  („Invalid redirect uri“); die Flowzer-Sitzung ist dann trotzdem beendet.
- **Entra ID:** Entra akzeptiert als `post_logout_redirect_uri` nur eine registrierte
  Redirect-URI. `https://<flowzer-host>/` muss deshalb zusätzlich als Redirect-URI der
  Plattform *Web* in der App-Registrierung des BFF stehen. Damit ist diese Adresse zugleich
  als Ziel für den Autorisierungscode zugelassen; beim vertraulichen Client mit PKCE ist das
  Risiko gering, weil ein abgefangener Code ohne Client-Secret und Code-Verifier nicht
  einlösbar ist. Die *Front-channel logout URL*
  der App-Registrierung betrifft den umgekehrten Weg (Abmeldung anderswo beendet Flowzer)
  und wird von Flowzer nicht ausgewertet. Dieser Weg ist nicht durch die Abnahme belegt.

Eine Abmeldung in einer anderen Anwendung desselben Identity Providers beendet eine
bestehende Flowzer-Sitzung weiterhin nicht (kein Back- oder Front-Channel-Logout).

### Sitzungsdauer und Erneuerung

Das Browser-Cookie enthält nur einen zufälligen Sitzungsschlüssel. Das Refresh-Token
(bei aktivem Provider-Logout zusätzlich das ID-Token) bleibt im API-Prozess. Vor Ablauf des Access-Tokens erneuert der BFF die Anmeldung
serverseitig und prüft Signatur, Issuer, API-Audience und Subject erneut; Rollen und
Gruppen werden durch den aktuellen Providerstand ersetzt. Parallele Anfragen teilen
einen Refresh. Ein widerrufener Grant beendet die Sitzung, ein vorübergehender
Provider-Ausfall ergibt 503 statt einer irreführenden Abmeldung. Die absolute Grenze
bleibt acht Stunden; ohne Refresh-Token gilt weiterhin die Access-Token-Laufzeit.

**Rollenentzug in laufenden Sitzungen:** Eine im Identity Provider entzogene Rolle wirkt
serverseitig bei der nächsten Token-Erneuerung; der BFF führt sie bei der ersten Anfrage
aus, die eintrifft, wenn das Access-Token in weniger als 60 s abläuft. Auch `GET /bff/session`
stößt diese Erneuerung selbst an. Die Konsole fragt die Sitzung ab deren erstem Laden
fest alle 5 Minuten ab, solange das Fenster sichtbar ist, und zusätzlich bei Rückkehr ins
Fenster; eine solche Zusatzabfrage verschiebt den festen Takt nicht. Ist die Konsole sonst untätig, löst die
regelmäßige Abfrage die Erneuerung aus, und API und Anzeige kippen mit derselben Abfrage. Hat
zuvor ein anderer Aufruf erneuert, folgt die Anzeige bei sichtbarem Fenster spätestens eine
Intervalllänge (5 Minuten) nach der serverseitigen Wirkung; bis dahin lehnt die API die
entzogenen Aktionen bereits mit 403 ab. **Empfehlung:** Die Access-Token-Laufzeit im
Identity Provider auf höchstens 5 Minuten setzen. Dann wirkt ein Entzug in einer laufenden
Sitzung serverseitig spätestens nach dieser Zeit, bei der ersten Anfrage danach; längere
Laufzeiten verschieben das entsprechend.

**Betriebsgrenze:** Dieser Sitzungsspeicher ist prozesslokal (höchstens 10.000 Sitzungen).
Ein API-Neustart verlangt einmalig eine neue SSO-Anmeldung. Mehrere API-Replikate
benötigen Sitzungsaffinität; ein verteilter, verschlüsselter Sitzungsspeicher ist
noch nicht implementiert. Weder Refresh-Token noch Access-Token stehen im Browser,
im BPMN oder in der allgemeinen Prozessablage; das ID-Token nur bei aktivem
Provider-Logout einmalig in der Abmeldeadresse.

### Update-Kompatibilität von Formularen und Workflows

`--migrate` ergänzt nach den SQL-Migrationen fehlende historische Formularbindungen
in einer eigenen PostgreSQL-Transaktion. Der Schritt prüft zunächst alle Kandidaten,
serialisiert konkurrierende Updates/Veröffentlichungen über Tabellensperren und
ändert erst danach die betroffenen Definitionen. Eine ausdrücklich referenzierte
Version oder genau eine vorhandene Veröffentlichung ist eindeutig. Mehrere mögliche
Fassungen werden **nicht** still auf „latest“ umgebogen: Die Update-Vorprüfung bricht
mit Workflow-ID und Formularreferenz ab, bevor Bindungen geschrieben werden.
Bereits vorhandene Snapshots, veröffentlichte Formulare und laufende Instanzen bleiben
unverändert. Der Compose-Migrationsdienst führt diesen technischen Schritt aus;
Nutzende bekommen dafür keine Migrationsansicht.

Die exakt bekannten JavaScript-Regeln der früher ausgelieferten Urlaubsantragsvorlage
werden beim Lesen automatisch in die serverprüfbare Zeitraumregel und eine benannte
lokale Zusammenfassung überführt. Die gespeicherte Quellversion bleibt unverändert.
Andere Scripts werden weder ausgeführt noch still entfernt. Individuelle inkompatible
Regeln müssen vor einem produktiven Update im konkreten Bestand geklärt werden.

### Entwurf und Veröffentlichung

`POST /definition` und `/definition/validate` verlangen nur ein lesbares BPMN-Dokument
mit sicherer Definitionskennung sowie die bestehenden Modellierungs-/Ordnerrechte.
Fehlende Formulare, Worker-Typen, KI-Verbindungen und fachliche Modellfehler verhindern
**nicht** das Speichern eines Entwurfs. Keine Secrets oder Provider werden dabei aufgelöst.
Erst `/definition/validate/deployment` und `/definition/deploy` erzwingen die ausführbare
Fähigkeitsmatrix und gebundene Fachkonfiguration. Ein gespeicherter oder abgewiesener
Entwurf ersetzt weder die aktive Workflow-Version noch die Definition laufender Instanzen.


## Lesender Keycloak-Verzeichnisabgleich

Der optionale M1-Abgleich uebernimmt Benutzer, Gruppenhierarchie und Mitgliedschaften aus
Keycloak in einen lokalen, atomar publizierten Snapshot. Keycloak bleibt fuehrend; Flowzer
ruft ausschließlich Token- und `GET`-Endpunkte der
[Keycloak Admin REST API](https://www.keycloak.org/docs-api/latest/rest-api/index.html) auf.
Passwoerter, Credentials, Rollen-Mappings und freie Attribute werden nicht in das
Verzeichnis kopiert. Für die konfigurierbare Formularanzeige werden seit #303 optional
E-Mail, Benutzername, Vorname und Nachname aus dem Standardprofil übernommen.

| Einstellung | Bedeutung |
|---|---|
| `IdentityDirectory__Enabled` | Opt-in; Standard ist `false` |
| `IdentityDirectory__ServerUrl` | technische HTTPS-Basisadresse des Keycloak-Servers, gegebenenfalls intern erreichbar |
| `IdentityDirectory__Issuer` | exakter, externer `iss`-Wert der Benutzer-Tokens; bildet zusammen mit `sub` die stabile Benutzeridentitaet |
| `IdentityDirectory__Realm` | zu lesender Realm |
| `IdentityDirectory__ClientId` | vertrauliches Servicekonto nur fuer die benoetigten Leseoperationen |
| `IdentityDirectory__ClientSecret` | ausschließlich zur Laufzeit aus dem Secret-Store; nie in `.env`, BPMN, Formularen oder Browserantworten speichern |
| `IdentityDirectory__RootGroupId` | optionaler Installations-Scope über die stabile Keycloak-Gruppen-ID; leer behält den bestehenden realmweiten Abgleich |
| `IdentityDirectory__SyncIntervalSeconds` | Intervall nach dem sofortigen Startlauf; 10 bis 86.400 Sekunden |

Im authentifizierten Betrieb muss zusaetzlich
`Authentication__JwtBearer__Roles__Operator` gesetzt sein. Anders als historische
Kompatibilitaetspolicies sind die neuen Verzeichnisendpunkte bei einem leeren Rollenwert
vollstaendig gesperrt. Im ausdrücklich lokalen `Authentication__Scheme=None`-Modus bleibt
die Entwicklungs-API offen.

Weitere begrenzte Einstellungen (`PageSize`, `MaxPages`, `MaxRetries`,
`RequestTimeoutSeconds`, `SynchronizationTimeoutSeconds`, `LeaseGraceSeconds`,
`MaxResponseBytes`, `TokenRefreshSkewSeconds`) besitzen sichere Defaults in
`appsettings.json`. Eine aktivierte, unvollstaendige oder unsichere Konfiguration beendet
den Hoststart mit einer generischen Validierungsmeldung, die kein Secret wiedergibt.

Das Keycloak-Servicekonto soll ueber feingranulare Rechte nur die verwendeten Benutzer-,
Gruppen-, Gruppen-Kinder- und Benutzergruppen-Endpunkte lesen duerfen. Nach der Einrichtung
ist mit einem negativen Test sicherzustellen, dass Schreiboperationen fuer dieses Konto
abgewiesen werden. Eine pauschale Realm-Administratorrolle ist nicht vorgesehen.

Der Startlauf und jeder Intervalllauf lesen alle Seiten. Erst nach vollstaendigem Erfolg
werden Snapshot und Status gemeinsam ersetzt. Ein Seiten-, Hierarchie-, Timeout- oder
Validierungsfehler laesst die letzte aktive Generation unveraendert. Fehlende Identitaeten
werden erst durch einen erfolgreichen Folgelauf historisch inaktiv; ihre lokalen IDs bleiben
auflösbar. Eine datenbankgestuetzte Lease verhindert parallele Importe durch mehrere
API-Prozesse und laesst nach Ablauf einen Neustart zu. Die Keycloak-Offset-Pagination ist
allerdings keine transaktionale Remote-Momentaufnahme; fuer sehr stark veraenderte Realms
bleibt ein spaeterer Event-/Delta-Abgleich sinnvoll.

Eine Deaktivierung in Keycloak entfernt die Person nach dem nächsten erfolgreichen Lauf aus
Auswahl und Suche, entzieht **ohne Installations-Scope** aber keinen Zugang: Ein bereits ausgestelltes Access-Token bleibt
bis zu seinem Ablauf gültig, bei Bearer-Aufrufen zusätzlich um die Uhrentoleranz der
JWT-Prüfung von einer Minute, also höchstens bis „Ablauf plus eine Minute“. Die Minute belegt
ein Integrationstest, die Abnahme in [docs/acceptance/auth.md](acceptance/auth.md) lief noch mit dem früheren Wert.

### Optionaler Gruppen-Scope einer Installation

Mit nicht leerer `IdentityDirectory__RootGroupId` werden nur diese Gruppe und ihre
Nachfahren geladen. Personen stammen aus deren Mitgliederlisten; globale User- und
Rootgruppen-Kataloge werden nicht gelesen. Zugehörige Standardprofile werden genau
einmal je Subject geladen, fremde Mitgliedschaften nicht übernommen. Ein während
des Imports verlorenes Mitglied wird nicht mehr publiziert; eine neue unbekannte
Untergruppe oder unvollständige Hierarchie verwirft den gesamten Lauf.
Ein Slash im einzelnen Gruppennamen ist dagegen erlaubt. Die Driftprüfung
berücksichtigt sowohl den Rohpfad als auch Keycloaks `~/`-Darstellung; Hierarchie
und Rechte stammen weiterhin aus stabilen IDs und der Child-Route, nicht aus
gezählten Pfadseparatoren. [Keycloak-Pfadvertrag](https://github.com/keycloak/keycloak/blob/main/server-spi-private/src/main/java/org/keycloak/models/utils/KeycloakModelUtils.java)
Provider-IDs bleiben opaque und unverändert. Insbesondere sind
[Keycloak-User-Storage-IDs](https://github.com/keycloak/keycloak/blob/main/docs/documentation/server_development/topics/user-storage/model-interfaces.adoc)
mit Doppelpunkten und wohlgeformtem Unicode keine UUIDs. Vor Folgeabrufen werden
unsichere URL-Segmente und fehlerhaftes UTF-16 abgewiesen; ein Escaping darf keinen
anderen Identitätsschlüssel erzeugen. Die strengere 256-Zeichen-Konfigurationsgrenze
für `RootGroupId` wird nicht auf externe User-Storage-IDs übertragen.

Der Scope ist eine Zugangsgrenze, **kein Ersatz für Rollen oder Aufgabenrechte**.
Jede Anwendungs-/Operator-/Worker-/KI-Policy und die Fallback-Policy benötigt dann
zusätzlich eine aktive, eindeutige `iss`/`sub`-Person mit aktueller Mitgliedschaft im
publizierten Teilbaum. Anzeigenamen, Token-Gruppen und Operatorrollen sind kein
Fallback. Die reine BFF-Sitzungsverwaltung bleibt zur Abmeldung erreichbar.
Ein früherer realmweiter Snapshot oder eine andere Wurzel öffnet die Installation
nicht; bis zum ersten vollständigen passenden Import bleibt der Zugang geschlossen.
Historische inaktive Directory-IDs bleiben für alte Vorgänge erhalten.

Ein Rechteentzug wirkt nach dem nächsten **erfolgreichen** Directory-Abgleich auch
mit einem noch gültigen Token. Bei Providerfehlern bleibt der letzte vollständige
Stand erhalten; das Sync-Intervall ist deshalb Teil der Betriebsabnahme. Ein fehlender
oder nicht lesbarer lokaler Stand öffnet keine Rechte. Auch technische Worker-Konten
benötigen eine ausdrücklich freigegebene Mitgliedschaft; keine pauschale Servicekonto-
oder Operatorausnahme. Scope ohne aktiven Abgleich oder ohne Authentifizierung wird
beim Start abgewiesen. Leerer Scope verändert bestehende Installationen nicht.

Für die TT-Demo ist die konkrete Wurzel-/Personalzuordnung separat freizugeben und
gegen den gemeinsamen Realm zu prüfen. Diese Option legt selbst keine Gruppen,
Mitgliedschaften oder TT-Abteilungsrechte an und aktiviert keine bestehende Installation.

Nur Operatoren sehen `GET /identity-directory/status` und starten bei Bedarf
`POST /identity-directory/sync`. Der Status enthaelt ausschließlich Zeitpunkte,
Generations-IDs, Zaehler und klassifizierte Fehler, aber keine Subjects, Gruppen,
Provideradresse oder Zugangsdaten. Der manuelle Aufruf stellt einen Lauf mit `202` in eine
begrenzte Warteschlange; `409` bedeutet, dass lokal bereits ein Lauf aktiv oder vorgemerkt
ist. Erfolg oder Fehler werden im Status sichtbar, die vorherige vollständige Generation
bleibt bei einem Fehler aktiv.

### Workflowgebundene Identitätssuche

`GET /identity-directory/workflows/{definitionId}/subjects` ist bewusst kein allgemeines
Adressbuch. Der Aufruf ist nur erfolgreich, wenn die Person den angegebenen Workflow über
die globale Modelliererrolle oder eine geerbte Ordnerzuständigkeit bearbeiten darf. Ein
unbekannter und ein fremder Workflow antworten mit demselben `404`-Problem-Details-Vertrag.

Pflichtparameter `query` enthält 2 bis 100 Zeichen. `kind` ist `all`, `user` oder `group`,
`limit` liegt zwischen 1 und 50 und ist standardmäßig 20. Weitere Query-Parameter wie ein
vom Browser erfundenes `includeInactive` erweitern die Auswahl nicht. Ohne erfolgreich
publizierten Snapshot antwortet die Suche mit `503`.

Jeder Treffer enthält einen Anzeigenamen, eine eindeutige Zusatzinformation und eine
typisierte stabile Referenz:

```json
{
  "subject": { "kind": "user", "id": "b0a4a83f-3a32-40ef-a089-267347279018" },
  "displayName": "Anna Muster",
  "detail": "keycloak-subject"
}
```

Bei Gruppen steht im Detail der vollständige Hierarchiepfad. Neu angeboten werden nur
aktive Identitäten. Die lokale ID bleibt über Synchronisationen stabil; Anzeigename und
Detail sind keine Berechtigungskennungen. Eine spätere Speicherung oder Veröffentlichung
muss die Referenz erneut gegen den dann aktiven Snapshot und dieselbe Serverpolicy prüfen.
Der vorhandene Freitextvertrag von `zeebe:assignmentDefinition` bleibt davon unverändert.
Für neue Aufgaben kann das Modell zusätzlich den ausdrücklich getrennten Directory-Modus
verwenden (siehe [Rollen und Zuweisungen](#rollen-und-zuweisungen)).

Die Sitzung besitzt eine absolute Grenze von acht Stunden. Vor dem Access-Token-Ablauf
prüft der serverseitige Refresh Rollen und Gruppen erneut. Ohne Refresh-Token endet
sie weiterhin mit dem Zugriffstoken. Unmittelbarer Provider-Widerruf vor Tokenablauf
(Backchannel-Logout/Introspection) ist noch nicht implementiert. Ohne
`Authentication__Bff__ProviderLogout` beendet der Logout nur die lokale Flowzer-Sitzung,
nicht die zentrale SSO-Sitzung beim Identity Provider; mit dem Schalter beendet er beide
(siehe [Abmeldung und Provider-Logout](#abmeldung-und-provider-logout)).

`GET /bff/session` liefert nur die minimale Benutzerprojektion samt serverseitig
ermittelten Fähigkeiten. Auch ein angemeldetes Konto ohne Freischaltung darf seine
Sitzung sehen, CSRF anfordern und sich abmelden; es erhält keine Fachfähigkeiten und
keinen Zugriff auf Fachendpunkte. Für jeden schreibenden Cookie-Aufruf lädt die Konsole über
`GET /bff/csrf` einen Request-Token und sendet ihn im Header `X-Flowzer-CSRF`; der
Token verbleibt nur im JavaScript-Speicher. Die Middleware verlangt zusätzlich einen
gleichen `Origin`. Auch `POST /bff/logout` ist geschützt. Ungültige oder fehlende
Nachweise liefern `400 application/problem+json` bevor ein Controller läuft.

Externe Clients verwenden weiter `Authorization: Bearer <token>` gegen die
Fachendpunkte. Sie sind nicht CSRF-gefährdet und benötigen deshalb keinen
CSRF-Header. Sobald ein Bearer-Header vorhanden ist, wird auch ein ungültiger Header
nicht auf eine Browser-Session zurückgefallen. Health-Endpunkte bleiben anonym.

Fehlen bei `Bff` Authority, Audience, Client-ID, Client-Secret oder Keyring-Pfad,
bricht der API-Host absichtlich mit einer klaren Konfigurationsmeldung ab. Der
Keyring darf weder mit der Konsole noch mit nicht vertrauenswürdigen Containern
gemeinsam gemountet werden, sonst wären geschützte Cookies nachbildbar.

Der TLS-Proxy muss eingehende Forwarded-Header ersetzen und externes Schema sowie
Host einschließlich eines Nichtstandardports weiterreichen. Die API wertet nur die
konfigurierten Netze/Adressen und höchstens `ForwardLimit` Stufen aus. Das Runtime-
Gateway und der Konsolen-nginx bewahren diese Werte; ein nicht zum Docker-Netz
passendes `FLOWZER_TRUSTED_PROXY_NETWORK` führt deshalb bewusst zu internem HTTP und
damit zu einer falschen OIDC-Callback-Adresse statt Forwarded-Headern blind zu trauen.

### Oberfläche

Es gibt genau eine: die React-Konsole (Image `flowzer-console`). Die frühere Blazor-Oberfläche
und ihr Image `flowzer-frontend` sind entfernt.

| Oberfläche | Image | Adresse bei Maass IT |
| --- | --- | --- |
| React-Konsole | `flowzer-console` | `flowzer.maass.it` |

Die Konsole richtet ihre Anzeige nach den serverseitig in `GET /bff/session`
projizierten Fähigkeiten: Was eine Rolle verlangt, die jemand nicht hat, bietet sie gar nicht
erst an. Die Entscheidung trifft in jedem Fall die API — die Oberfläche erspart nur den Weg
zu einer Ablehnung. Ihr Aufbau ist in `src/FlowzerConsole/README.md` beschrieben.

Der produktive OIDC-Client ist vertraulich und besitzt als einzige Browser-Callback-URI
`https://<flowzer-host>/bff/signin-oidc`; mit Provider-Logout kommt die
Post-Logout-Redirect-URI `https://<flowzer-host>/` hinzu. SPA-Redirect-URIs, stille Token-Erneuerung und
Browser-OIDC-Variablen gehören nicht mehr zum Flowzer-Deployment. Die konkrete
Identity-Provider-Konfiguration ist installationsspezifisch und wird vor dem Einsatz gegen
die tatsächliche Zielumgebung geprüft.

### API-Vertrag

Alle JSON-Antworten tragen denselben Umschlag: `{ "successful": true, "result": …, "errorMessage": null }`. Ein Client liest Erfolg und Fehler damit an derselben Stelle, unabhängig vom Endpunkt. Ausgenommen sind bewusst nur `GET /definition/xml/{guid}`, das ein XML-Dokument liefert, die Health-Endpunkte mit ihrem schlanken Probe-Vertrag und die Browser-Fassade unter `/bff` (Sitzung, CSRF, Abmeldung) mit ihren eigenen DTOs.

Die Außenansicht liegt als Schnappschuss in `docs/openapi.json` und wird von einem Test gegen die erzeugte Beschreibung verglichen. Eine gewollte Änderung wird mit `scripts/ci/update-openapi-snapshot.sh` neu festgeschrieben und mit eingecheckt; eine ungewollte fällt in der CI auf, statt beim Client.

### Service-Tasks

Service-Tasks werden von eigenen Diensten abgearbeitet, nicht von der Engine. Der Vertrag steht in [SERVICE-TASK-WORKER.md](SERVICE-TASK-WORKER.md).

### Mitgelieferte Konnektoren

Fuer HTTP-Aufrufe und E-Mail bringt Flowzer zwei eingebaute Worker mit. Sie laufen im
API-Prozess, benutzen aber dieselbe Auftragsvergabe wie ein externer Worker; die Engine kennt
keinen Sonderpfad fuer sie. Beide sind standardmaessig aus, und beide tun ohne ausdrueckliche
Freigabeliste nichts: Der HTTP-Konnektor ruft ohne freigegebenen Host keine Adresse auf, der
E-Mail-Konnektor versendet ohne freigegebene Empfaengerdomaene nichts. Ein aktivierter
E-Mail-Konnektor ohne Absender oder SMTP-Server laesst die Installation gar nicht erst
starten.

```bash
Connectors__Http__Enabled=true
Connectors__Http__AllowedHosts__0=api.example.com
Connectors__Email__Enabled=true
Connectors__Email__From=flowzer@example.com
Connectors__Email__AllowedRecipientDomains__0=example.com
Connectors__Email__Smtp__Host=smtp.example.com
Connectors__Email__Smtp__PasswordSecretName=SMTP
```

Das Passwort steht dann in `FLOWZER_CONNECTOR_SECRET_SMTP` und wird — wie die KI-Secrets —
ausschliesslich zur Container-Laufzeit aus dem Secret-Store injiziert, nie in `.env` oder in
eine Compose-Vorlage. Eingaben, Ergebnisse, Fehlerabbildung und Grenzen stehen in
[CONNECTORS.md](CONNECTORS.md).
### Eingehende Auslöser

Ein fremdes System — Ticketsystem, Shop, Formulardienst — startet über `POST /trigger/{key}`
einen Workflow oder stellt einer wartenden Instanz eine Nachricht zu, **ohne Anmeldung** und
ausgewiesen allein durch eine HMAC-Signatur über Zeitstempel und Körper. Zweck, Sicherheitsmodell
und Beispiele stehen in [INBOUND-TRIGGERS.md](INBOUND-TRIGGERS.md).

| Einstellung | Standard | Bedeutung |
|---|---|---|
| `InboundTriggers__SecretKey` | *leer* | Installationsweiter Schlüssel, unter dem die Geheimnisse der Auslöser versiegelt liegen. **Ohne ihn nimmt die Installation keinen Auslöser an.** Mindestens 32 Zeichen; ein kürzerer Wert hält den Start an. |
| `InboundTriggers__PermitLimit` | `60` | Aufrufe je Auslöser und Fenster, zusätzlich zum allgemeinen Kontingent je Aufrufer |
| `InboundTriggers__WindowSeconds` | `60` | Länge dieses Fensters |

Der fehlende Standardwert ist Absicht — wie die leere Freigabeliste ausgehender Webhooks: Ein
eingebauter Schlüssel stünde im Quelltext und wäre damit keiner. Geht der Schlüssel verloren,
antwortet jeder Aufruf mit 401; die Auslöser und ihre Adressen bleiben bestehen und brauchen über
`rotate-secret` ein neues Geheimnis. Er gehört deshalb in die gesicherten Zugangsdaten der
Installation, nicht nur in eine Compose-Datei.

Die Verwaltung unter `/inbound-trigger` verlangt die Betriebsrolle; in der Konsole liegt sie
unter **Betrieb → Auslöser** (`/triggers`). Beide Pfade — `trigger` und `inbound-trigger` — stehen
in der Weiterleitungsliste des Gateways (`deploy/console/entrypoint.sh`);
`tests/ui-smoke/check-gateway-routes.sh` prüft das.

Die Migration `019_inbound_triggers.sql` legt die Tabelle `inbound_triggers` an. Vor dem Upgrade
wie üblich in einer Testinstallation anwenden.

### KI-Verbindungen

Die sichere Verwaltungsbasis fuer Providerfamilie, Datenflussgrenze und ausschließlich
serverseitig aufgeloeste Secret-Referenzen ist in [AI-CONNECTIONS.md](AI-CONNECTIONS.md)
dokumentiert. Cloud- und lokale Verarbeitung sind getrennte Installations-Opt-ins. Das
aktuelle Paket bindet beim Workflow-Deployment eine unveränderliche Verbindungsrevision,
erzeugt pro aktivem KI-Token genau einen internen Lauf und führt ihn bei ausdrücklicher
Aktivierung bis zum atomaren BPMN-Ergebniscommit aus. Die Use-Rolle sieht nur aktive
Verbindungen; die Manage-Rolle darf auch deaktivierte aktuelle Metadaten pflegen. Historische
Revisionen sind ausschließlich ein interner Runtimevertrag.

Der Executor ist standardmäßig abgeschaltet:

| Einstellung | Standard | Grenze |
|---|---:|---:|
| `AiExecution__Enabled` | `false` | explizites Opt-in |
| `AiExecution__PollIntervalSeconds` | `5` | 1–3.600 |
| `AiExecution__BatchSize` | `10` | 1–100 parallele Claims |
| `AiExecution__LeaseSeconds` | `600` | 10–3.600 |
| `AiExecution__HeartbeatSeconds` | `30` | 1 bis kleiner als Lease |
| `AiExecution__RetryBaseSeconds` | `30` | 1–3.600 |
| `AiExecution__MaximumRetrySeconds` | `900` | Retrybasis bis 86.400 |

Ein aktivierter Dienst führt keine Werkzeuge aus. Er wiederholt nur fest klassifizierte
temporäre Providerfehler innerhalb des am Lauf gebundenen Versuchslimits. Lease-Verlust und
unklare Ausgänge bleiben für Recovery beziehungsweise Störungsbearbeitung stehen.

### Rollen und Zuweisungen

Vier Ebenen, die unabhängig voneinander wirken:

1. **Zugang** (`RequiredRole`): Wer Flowzer überhaupt benutzen darf. Ohne die Rolle antwortet jeder Fachendpunkt 403.
2. **Fähigkeiten** (`Roles:Modeler`, `Roles:Operator`, `Roles:Worker` sowie die
   getrennten KI-Use-/Manage-Rollen): Wer veröffentlichen, Betrieb einsehen, technische
   Aufträge bearbeiten oder KI-Verbindungen verwenden/verwalten darf. Endpunkte mit
   einer dieser Rollen verlangen weiterhin Anmeldung und Zugangsrolle.
3. **Zuständigkeit für einen Ordner**: Wer einen Ausschnitt des Katalogs bearbeiten und weiterreichen darf, auch ohne die Rolle fürs Modellieren. Siehe [Ordner und Delegation](#ordner-und-delegation).
4. **Zuweisung im Modell**: Welche Aufgaben eine Person sieht.

User Tasks besitzen zwei ausdrücklich getrennte Zuweisungsmodi:

- **Text (kompatibler Standard):** `zeebe:assignmentDefinition` mit `assignee`,
  `candidateUsers` und `candidateGroups`. Eine Aufgabe ohne jede Angabe bleibt für alle
  Zugelassenen sichtbar. Ist etwas angegeben, sieht sie nur, wer genannt ist oder zu einer
  genannten Gruppe gehört.
- **Directory:** eine versionierte Flowzer-Erweiterung mit stabilen lokalen UUIDs. Der direkte
  Bearbeiter und Benutzerkandidaten sind Benutzerreferenzen, Kandidatengruppen bleiben
  Gruppenreferenzen:

  ```xml
  <flowzer:taskAssignment mode="directory"
      assigneeId="10000000-0000-0000-0000-000000000001"
      candidateUserIds="10000000-0000-0000-0000-000000000002"
      candidateGroupIds="20000000-0000-0000-0000-000000000001" />
  ```

  Das Definitions-Element muss dafür den Namespace
  `xmlns:flowzer="https://flowzer.io/schema/bpmn/1.0"` deklarieren. Directory- und
  Zeebe-Textwerte dürfen an derselben Aufgabe nicht gemischt werden. Beim Deployment werden
  alle Referenzen erneut gegen den aktiven Snapshot, ihre Art und ihren Aktivstatus geprüft.

Wer die Operator-Rolle trägt, sieht in beiden Modi alle Aufgaben.

Nur im Textmodus zählt für den Abgleich jede Kennung, die im Token steht:
`preferred_username`, `email`, `upn`, `unique_name`, `name`, `sub`, `oid`. Gruppen kommen aus
dem `groups`-Claim. Keycloak liefert Gruppen als Pfad (`/abteilungen/buchhaltung`); im Modell
genügt der Gruppenname. Nennt das Modell selbst einen Pfad, muss dieser genau stimmen, damit
`/extern/buchhaltung` nicht auf `/intern/buchhaltung` passt. Groß- und Kleinschreibung spielt
keine Rolle, ein Teiltreffer zählt nicht.

Im Directory-Modus gilt dieser Namensabgleich ausdrücklich **nicht**. Der Server ordnet die
angemeldete Person ausschließlich über das exakte `(Issuer, Subject)` einem aktiven lokalen
Benutzer zu und prüft dessen stabile ID beziehungsweise aktuelle direkte Mitgliedschaften.
Anzeigename, E-Mail, der technische Flowzer-Benutzerwert und Gruppen-Claims sind kein
Fallback. Fehlt der aktive Snapshot oder wurde die Identität deaktiviert, antworten Liste,
Formular, Abschluss und Vorgangsübersicht für normale Benutzer geschlossen wie bei einer
unbekannten Ressource. Laufende Aufgaben behalten ihre gespeicherten Referenzen; aktuelle
Mitgliedschaften und Aktivstatus entscheiden weiterhin über den Zugriff.

Aufgaben, die vor der Einführung dieser Auswertung entstanden sind, tragen die
Zuweisungsfelder nicht. Sie werden beim Lesen aus dem BPMN-Element im gespeicherten Token
nachgezogen; eine Datenwanderung in der Ablage ist nicht nötig. Ein fehlender
`flowzer:taskAssignment` bedeutet immer Textmodus und löst keine automatische Migration
anhand gleichlautender Verzeichniseinträge aus.

Diagramm und Gliederung zeigen vor der Bearbeitung die Wahl **Freitext** oder **Bekannte
Benutzer/Gruppen**. Die bekannte Auswahl sucht ausschließlich über
`GET /identity-directory/workflows/{definitionId}/subjects`; der Server prüft dabei erneut
die Modellierungsberechtigung des konkreten Workflows und gibt höchstens 20 aktive Treffer
zurück. Anzeigename und Zusatzinformation werden nur dargestellt, in das BPMN gelangen
ausschließlich stabile UUIDs. Bereits gespeicherte aktive UUIDs werden über denselben
workflowgebundenen Pfad einzeln aufgelöst; deaktivierte oder nicht mehr bekannte Werte bleiben
als warnender ID-Chip sichtbar und werden nicht automatisch ersetzt. Ein Wechsel in den
Directory-Modus wird erst mit der ersten Auswahl in das Diagramm geschrieben. In der
Gliederung bleibt ein noch leerer Directory-Entwurf speicherbar; nur die Veröffentlichung ist gesperrt.

Jede Ablehnung mit 403 trägt den Header `X-Flowzer-Access-Denied`: `application` heißt, dass das Konto Flowzer nicht benutzen darf, `capability` heißt, dass nur diese eine Handlung fehlt. Die Oberfläche zeigt nur im ersten Fall den Hinweis auf die fehlende Freischaltung.

Objektbezogene Instanzprojektionen beschränken Antragsteller und aktuell berechtigte
Bearbeiter auf den benötigten Kontext; Diagnose verlangt die konfigurierte
Operator-Fähigkeit. Die erste belastbare Vorgangshistorie liefert ausschließlich
datensparsame Human-Task-Lifecycle-Fakten; weitere Ereignisarten und feldbezogene
Rechte bleiben offene Pakete. Was jemand am Katalog *ändern* darf, richtet sich
zusätzlich nach den Ordnern (nächster Abschnitt). Wer zugelassen ist, entscheidet bei
konfigurierter `RequiredRole` der Identity Provider über die Rollenzuweisung. Ohne
`RequiredRole` genügt jedes gültige Token des Issuers, was in Realms mit
Selbstregistrierung zu weit ist.

### Sicherer Aufgabenabschluss (M0-Teilpaket)

`POST /usertask` und der kompatible Altpfad `POST /form/result` verwenden denselben
`UserTaskCompletionService`. Der Body bleibt unverändert: `processInstanceId`,
`tokenId`, `flowNodeId` und optionale `data`. Akteur und Operator-Fähigkeit kommen
ausschließlich aus dem serverseitig geprüften Request-Kontext.

Im bestehenden Engine-Mutationszyklus werden Subscription, aktives menschliches
Token, Instanz-/Definitionsbindung und Zuweisung erneut geprüft. Fehlende,
mehrdeutige, bereits abgeschlossene und fremde Aufgaben liefern denselben `404`-
Umschlag (`successful: false`); fehlende Anmeldung liefert `401`. Eine fehlende
Subscription ist auch für Operatoren keine Erlaubnis. Die bestehende Operator-
Ausnahme sowie unzugewiesene, für alle Zugelassenen offene Aufgaben bleiben erhalten.
**In Produktionskonfigurationen `Roles:Operator` ausdrücklich setzen:** Ein leerer
Rollenname gewährt die Fähigkeit nach dem bisherigen Konfigurationsvertrag allen
Zugelassenen, also auch den Zugriff auf fremd zugewiesene Aufgaben.

`TokenDto.completedByUserId` und das persistierte Token enthalten den Akteur
getrennt von Formulardaten. `data.UserId` wird als Kompatibilitätswert mit dem
verifizierten Akteur überschrieben. Historische Tokens ohne diese neue Eigenschaft
bleiben lesbar (`null`/nicht vorhanden); historische Formulardaten werden **nicht**
nachträglich als verifizierter Akteur übernommen. Es ist keine Schemaänderung an
bestehenden JSON-Token-Dokumenten erforderlich.

Grenzen: Der Zyklus verwendet das vorhandene Storage-Transaktionsinterface und
eine prozesslokale Sperre. Dateiablage hat weiterhin **keinen Rollback** und bleibt
Einzelprozess. Mit PostgreSQL trägt zusätzlich der Advisory-Lock der Instanz; der
gleichzeitige Abschluss derselben Aufgabe aus zwei API-Prozessen ist unter
[Mehrprozessbetrieb](#mehrprozessbetrieb) belegt. Persistente Idempotenzschlüssel schützen
die direkten HTTP-Starts und -Abschlüsse. Der Human-Task-Lifecycle besitzt eine
append-only Auditspur mit objektberechtigter Minimalprojektion. Instanzrechte und das
begrenzte Formular-Prüfprofil werden in eigenen Abschnitten beschrieben. Ohne
`Idempotency-Key` wird ein wiederholter Abschluss weiterhin mit `404` abgelehnt; mit
Schlüssel liefert der gemeinsame Abschlussweg die gespeicherte Erfolgswiederholung.

### Ordner und Delegation

Workflows liegen in einem Ordnerbaum (`/folder`, Feld `folderId` am Katalogeintrag). An jedem Ordner hängt die Zuständigkeit für alles, was darin liegt:

| Rolle am Ordner | Darf |
|---|---|
| `editor` — Bearbeiten | Workflows im Ordner anlegen, ändern, veröffentlichen, löschen und in einen anderen Ordner verschieben, für den dieselbe Person ebenfalls berechtigt ist |
| `steward` — Fachverantwortung | alles davon, zusätzlich Unterordner anlegen, den Ordner umbenennen und verschieben sowie die Zuweisungen des Ordners pflegen |

Regeln, die im Betrieb zählen:

- **Vererbung nach unten.** Eine Zuweisung gilt für ihren Ordner und für alle Unterordner. Nach unten kann sie nur stärker werden, nie schwächer — sonst ließe sich ein geerbtes Recht durch einen Unterordner aushebeln.
- **Die oberste Ebene bleibt der Rolle fürs Modellieren vorbehalten.** Sie gehört niemandem im Besonderen; wer nur einen Ordner verantwortet, soll nicht nebenbei neue Wurzeln anlegen können.
- **Die Rolle `Roles:Modeler` gilt weiterhin überall.** Ist kein Rollenname konfiguriert (nur mit `LegacyPermissiveRoles=true` zulässig), ist sie für alle Zugelassenen erfüllt — dann ändert sich gegenüber der bisherigen Installation nichts, und alle Ordner stehen allen offen.
- **Lesen und Starten bleiben offen.** Ordner schränken die Sicht auf den Katalog nicht ein und verhindern auch keinen Instanzstart; sie regeln ausschließlich das Ändern.
- **Verschieben braucht beide Enden.** Ein Workflow lässt sich nur bewegen, wenn die Berechtigung sowohl im Herkunfts- als auch im Zielordner besteht.
- **Löschen nur, wenn leer.** Ein Ordner mit Unterordnern oder Workflows antwortet mit 409 und nennt die Anzahl.

Ordnerzuweisungen besitzen einen expliziten `referenceMode`:

- `text` ist der kompatible Standard für bisherige Kennungen. Er wertet `subjectKind` und
  `subject` weiterhin gegen `preferred_username`, `email` und `groups` aus.
- `directory` verlangt zusätzlich `subjectRef` mit `kind` und stabiler lokaler UUID.
  Die API prüft neue Referenzen gegen den aktiven Snapshot und ersetzt den mitgesendeten
  Anzeigenamen durch die serverseitige Projektion. Zugriff entsteht nur über das exakte
  `(Issuer, Subject)` oder eine aktive direkte Gruppenmitgliedschaft.

Beide Modi werden weder automatisch ineinander umgewandelt noch per Anzeigename verknüpft.
Details und Beispiele stehen in [Ordnerzuweisungen](FOLDER-DIRECTORY-ASSIGNMENTS.md).

Bestehende Katalogeinträge tragen kein `folderId` und liegen damit auf der obersten Ebene; ein Umzug ist nicht nötig.

Für den Pilotbetrieb mit Identity Provider und Frontend-Anmeldung siehe [RUNBOOK-PILOT.md](./RUNBOOK-PILOT.md).

## CORS

Abschnitt `Cors:AllowedOrigins` (Array). Konfigurierte Origins werden exakt zugelassen. Ohne Konfiguration erlaubt der Development-Modus weiterhin jede Origin (Vite-Dev-Server, Playwright); alle anderen Umgebungen setzen keine CORS-Header. Hinter dem Konsolen-nginx laufen API und Oberfläche unter derselben Origin und brauchen kein CORS.

```bash
Cors__AllowedOrigins__0=https://flowzer.example.com
```

## Instanzen abbrechen

`POST /instance/{instanceId}/cancel` terminiert aktive und wartende Tokens und entfernt offene Subscriptions. Beendete Instanzen antworten mit 409, unbekannte mit 404. Der Aufruf verlangt einen aufgelösten Benutzerkontext. Eine BPMN-Kompensation bereits ausgeführter Aktivitäten findet nicht statt.

In der Konsole steht der Abbruch in der Instanzansicht („Instanz abbrechen"), nur für laufende Instanzen und nur mit Betriebsrecht; er verlangt eine ausdrückliche Bestätigung. Instanzliste und Instanzansicht nennen die Workflow-Version, an die eine Instanz gebunden ist (`definitionVersion` in `ProcessInstanceInfoDto`; `null`, wenn die gebundene Definition nicht mehr vorliegt).

Eine abgebrochene Instanz gilt als **fertig**, nicht als fehlgeschlagen: Sie erscheint in der Instanzliste unter „Fertig" mit dem Status „Abgebrochen". Denselben Zustand (`Terminated`) erreicht auch ein Terminate-Endereignis im Modell — etwa der abgelehnte Urlaubsantrag aus `examples/urlaubsantrag`. Als Fehler zählen nur `Failed`-Instanzen.

## Störungen

Eine **Störung** ist etwas, das ohne Eingriff liegen bleibt. Flowzer kennt davon genau zwei Arten, und beide werden **abgeleitet**, nicht geführt — es gibt keine Störungstabelle:

| Art | Was sie bedeutet | Woran sie erkannt wird |
| --- | --- | --- |
| `jobExhausted` | Ein Service-Task-Auftrag hat keine Versuche mehr und wartet auf einen Eingriff | `retries == 0` am Auftrag |
| `instanceFailed` | Eine Instanz ist gescheitert, etwa an einem ungefangenen BPMN-Fehler | Instanzzustand `Failed` |

Eine eigene Ablage daneben könnte nur noch veralten: Beide Zustände stehen bereits vollständig in Auftrag und Instanz, und eine zweite Quelle müsste bei jedem Abbruch, jeder Migration und jedem Neustart mitgepflegt werden. Abgebrochene Instanzen (`Terminated`) sind **keine** Störung — sie sind ein regulärer Ausgang. KI-Läufe stehen ebenfalls nicht in der Liste; sie haben einen eigenen Lauf- und Freigabevertrag.

### Endpunkte

`GET /operations/incidents` (Betriebsrolle) liefert alle Störungen, neueste zuerst. Je Eintrag:

| Feld | Bedeutung |
| --- | --- |
| `kind` | `jobExhausted` oder `instanceFailed` |
| `instanceId`, `metaDefinitionId`, `definitionId`, `definitionName` | Der betroffene Vorgang; `definitionName` fällt auf die technische Kennung zurück, wenn es keinen Katalognamen gibt |
| `flowNodeId`, `flowNodeName` | Der Schritt. Bei `instanceFailed` der Knoten des jüngsten gescheiterten Tokens unterhalb des Master-Tokens — nicht der Prozess selbst |
| `jobId`, `jobType` | Nur bei `jobExhausted` |
| `message` | `lastErrorMessage` des Auftrags bzw. `failureReason` der Instanz |
| `since` | Bei `jobExhausted` `retryAt`, ersatzweise `createdAt` des Auftrags — weil der letzte Fehlschlag keine Wartezeit mehr setzt, in aller Regel der Anlagezeitpunkt. Bei `instanceFailed` der Endezeitpunkt der Instanz, also der letzte Statuswechsel ihrer Tokens |
| `manualRetries` | Wie oft dieser Auftrag schon von Hand freigegeben wurde. Bewusst **nicht** „verbrauchte Versuche": Die Engine speichert nur die verbleibenden, und eine Freigabe setzt sie neu — die Gesamtzahl der Anläufe ließe sich daraus nur raten |
| `variables` | Die aktuellen Eingaben des Auftrags, damit die Korrektur sie vorbelegen kann. Dieselben Daten, die `GET /job` derselben Rolle ohnehin liefert |

`GET /operations/diagnostics` trägt zusätzlich nur die Zähler unter `incidents.jobExhausted` und `incidents.instanceFailed`. Die Betriebsseite zeigt damit ihre Kachel, ohne bei jedem Abruf die Eingaben aller liegen gebliebenen Aufträge mitzuladen.

### Erneut freigeben

```http
POST /job/{jobId}/retry
{ "retries": 2, "variables": { "iban": "DE02120300000000202051" } }
```

Der Endpunkt verlangt die **Betriebsrolle**, nicht die Worker-Rolle: Wer einen Auftrag mit verbrauchten Versuchen wieder in die Warteschlange stellt, entscheidet, dass ein Schritt mit Seiteneffekt ein weiteres Mal läuft — gegebenenfalls mit anderen Werten.

- **Vorbedingung:** Der Auftrag liegt tatsächlich (`retries == 0`) und niemand hält eine gültige Sperre darauf. Sonst **409** mit Problem Details; ein unbekannter oder verwaister Auftrag (sein Token wartet nicht mehr) antwortet mit **404**, `retries` außerhalb von 1 bis 100 mit **400**.
- **Wirkung:** `retries` wird gesetzt, `retryAt`, `lockedBy` und `lockedUntil` werden geleert. `lastErrorMessage` **bleibt** stehen — sie ist der einzige Hinweis darauf, warum jemand eingegriffen hat.
- **Eingabekorrektur:** `variables` werden in die vorhandenen Eingaben **hineingemischt**. Genannte Schlüssel werden überschrieben, ungenannte bleiben; ohne `variables` ändert sich an den Eingaben nichts. Der Worker sieht die korrigierten Werte beim nächsten `POST /job/fetch`.
- Alles zusammen läuft unter der Vergabesperre und der Zeilensperre der Instanz, in einer Transaktion wie die übrigen Job-Operationen. Die Vorbedingung wird **innerhalb** dieser Sperren neu gelesen; sonst könnte ein Worker zwischen Prüfung und Schreiben übernehmen und bekäme seine Versuche unter der Hand zurückgesetzt.
- Ein per Webhook angemeldeter Worker erfährt von der Freigabe auf demselben Weg wie von einem neuen Auftrag: Der Hintergrunddienst sieht den Auftrag beim nächsten Durchgang wieder als verfügbar und meldet ihn erneut.

Eine **gescheiterte Instanz** lässt sich nicht erneut ausführen; `Failed` bleibt `Failed`. Für sie gibt es Abbruch und Migration, und die Begründung steht in `failureReason` (nur mit Diagnoseberechtigung).

### Audit

Jede Freigabe hinterlässt einen Eintrag in `retryHistory` am Auftrag mit **Zeitpunkt, Benutzerkennung, vergebenen Versuchen und den Namen der korrigierten Eingaben** — nie deren Werten. Die Spur wird gelesen, wenn niemand mehr weiß, was in den Feldern stand; die Werte selbst stehen im Auftrag und gehören nicht ein zweites Mal daneben. Über die Benutzerkennung hinaus werden keine personenbezogenen Daten gespeichert.

Warum dort und nicht in der [append-only Vorgangshistorie](PROCESS-HISTORY.md): Diese ist an Human Tasks gebunden (`userTaskId`, Aktionen `claim`/`release`/`assign`/`delegate`/`complete`) und enthält **ausdrücklich keine Benutzer-IDs**. Eine `job-retry`-Aktion mit Akteur würde beide Regeln brechen. Der `RuntimeNodeEvent`-Vertrag scheidet aus demselben Grund aus: Er ist datensparsam ohne Akteur und beschreibt Knotenzustände, keine Betriebshandlungen. Beides wären Verträge, die man für eine Zeile aufweicht.

**Grenze, bewusst:** Die Spur lebt so lange wie der Auftrag. Schließt der Worker ihn ab, verschwindet sie mit ihm. Dauerhaft bleibt nur der Logeintrag der Freigabe (Auftrags- und Benutzerkennung, Zahl der Versuche; keine Werte). Eine instanzweite Störungshistorie über das Auftragsende hinaus braucht einen eigenen Ereignistyp mit eigener Aufbewahrungsregel — siehe „Bewusst noch offen".

### In der Konsole

Die Betriebsseite führt den Abschnitt **Störungen** mit den Zählern aus der Diagnose und der Liste aus `/operations/incidents`: Art, Workflow, Schritt, Meldung, Alter und ein Sprung zur Instanz. Liegt ein Auftrag, steht dort „Erneut freigeben" mit einem Dialog für die Anzahl Versuche (Standard 1) und ein JSON-Feld „Eingaben korrigieren", vorbelegt mit den aktuellen Eingaben. Ungültiges JSON blockiert das Absenden mit einem Hinweis. Dieselbe Aktion steht in der Instanzansicht, wenn genau dieser Vorgang einen liegen gebliebenen Auftrag hat; die Instanzansicht zeigt außerdem die Begründung einer gescheiterten Instanz.
## Instanzen löschen

`DELETE /instance/{instanceId}` entfernt eine **beendete** Instanz endgültig und verlangt das
Betriebsrecht. Eine beendete Instanz antwortet mit `204`, eine noch laufende mit `409`
(`The process instance is still running` — sie muss zuerst abgebrochen werden), eine unbekannte
Kennung mit `404`. Laufende Instanzen werden auf diesem Weg nie gelöscht.

Gelöscht wird nicht nur der Listeneintrag, sondern alles, was an der Instanz hängt — dieselbe
Liste wie bei der Aufbewahrung, siehe unten.

In der Konsole steht die Aktion in der Instanzansicht („Instanz löschen"), nur für beendete
Instanzen und nur mit Betriebsrecht, hinter einer ausdrücklichen Rückfrage, die den betroffenen
Workflow nennt und aufzählt, was mitgeht.

## Aufbewahrung

Beendete Instanzen bleiben ohne Aufbewahrungsfrist für immer liegen. Die Datenbank wächst damit
unbegrenzt, und personenbezogene Vorgangsdaten bleiben länger gespeichert, als sie gebraucht
werden. Die Aufbewahrung löscht beendete Instanzen nach einer konfigurierten Frist.

**Der Default ist aus.** Eine Frist ist eine Entscheidung des Betreibers über fremde
Vorgangsdaten; sie kommt nicht durch ein Update in eine Installation, die nie darum gebeten hat.

### Konfiguration

| Schlüssel | Bedeutung |
| --- | --- |
| `Retention__FinishedInstances__Days` | Frist in Tagen. Ohne Wert oder `0`: Aufbewahrung aus, der Hintergrunddienst läuft nicht an. |
| `Retention__FinishedInstances__PollIntervalMinutes` | Abstand zweier Läufe in Minuten, 1 bis 10080. Default `60`. |
| `Retention__FinishedInstances__BatchSize` | Höchstzahl der je Lauf gelöschten Instanzen, 1 bis 10000. Default `100`. |

Die Werte werden beim Hoststart validiert; eine unbrauchbare Angabe verhindert den Start, statt
eine halb aktive Aufbewahrung zu erzeugen. Im Compose-Stack stehen sie als
`FLOWZER_RETENTION_DAYS`, `FLOWZER_RETENTION_POLL_INTERVAL_MINUTES` und
`FLOWZER_RETENTION_BATCH_SIZE` (siehe `.env.example`).

Die Stapelgrenze ist kein Leistungsdetail: Wird die Aufbewahrung auf einem gewachsenen Bestand
erstmals eingeschaltet, sind womöglich zehntausende Instanzen sofort fällig. Sie werden über
mehrere Läufe abgearbeitet, nicht in einem Zug.

### Reihenfolge: global und je Workflow

Jeder Katalogeintrag trägt ein optionales `retentionDays`:

| `retentionDays` | Wirkung |
| --- | --- |
| nicht gesetzt (`null`) | Es gilt die installationsweite Frist. |
| `0` | **Nie löschen** — auch dann nicht, wenn installationsweit eine Frist gilt. Für aufbewahrungspflichtige Vorgänge. |
| `> 0` | Diese Frist gilt, **kürzer wie länger** als die installationsweite. |

Gesetzt wird der Wert über die vorhandenen Metadaten-Endpunkte `POST /definition/meta` und
`PUT /definition/meta` (dieselbe Berechtigung wie das Umbenennen); negative Werte werden mit
`400` abgelehnt. In der Konsole steht die Einstellung im Workflow-Katalog als eigener Knopf an
der Workflow-Kachel („Aufbewahrung für … festlegen"), mit drei ausdrücklichen Optionen statt
eines Zahlenfelds mit Sonderbedeutungen.

Das Workflow-Metadatum allein aktiviert die Aufbewahrung **nicht**: Läuft der Dienst mangels
installationsweiter Frist nicht, bleibt auch ein Workflow mit `retentionDays = 30` unberührt.

### Welche Instanzen erfasst werden

Erfasst sind ausschließlich Instanzen in einem Endzustand: `Completed`, `Terminated`
(abgebrochen) und `Failed`. **Gestörte Instanzen sind bewusst dabei.** Eine Störung ist nach
Ablauf der Frist Historie wie jeder andere Ausgang auch; würde `Failed` ausgenommen, sammelte
die Installation ausgerechnet den Bestand dauerhaft an, dessen Daten am wenigsten gebraucht
werden — und der Betrieb hätte eine wachsende Halde, die nie jemand aufräumt. Wer einzelne
gestörte Vorgänge dauerhaft braucht, setzt am betroffenen Workflow `retentionDays = 0`.

**Laufende Instanzen werden nie angefasst.** Die Auswahlabfrage liefert nur beendete Instanzen,
und jede einzelne wird vor dem Löschen unter der Engine-Sperre erneut frisch gelesen und noch
einmal geprüft: Eine Instanz, die zwischen Auswahl und Löschung durch eine nachgereichte
Nachricht wieder angelaufen ist, bleibt stehen.

### Der Endzeitpunkt

Die Ablage führt **keinen eigenen Instanzzeitstempel** — `ProcessInstanceInfo` kennt weder ein
Start- noch ein Endefeld. Als Ende gilt deshalb der **letzte Zustandswechsel eines Tokens**
(`Token.LastStateChangeTime`). Das ist dieselbe Ableitung, die die Instanzliste und die
Instanzansicht als „beendet am …" anzeigen (`ProcessInstanceLifetime`): Eine Instanz verschwindet
nach genau der Frist, die dort ablesbar ist.

Eine beendete Instanz **ohne Tokens** lässt sich nicht datieren und bleibt ausdrücklich stehen,
statt mangels Datum sofort gelöscht zu werden. Solche Datensätze sind ein Altlastfall und fallen
im Bestand auf; sie verschwinden über `DELETE /instance/{id}` oder mit ihrem Workflow.

### Was gelöscht wird

Eine Löschung — von Hand wie durch die Aufbewahrung — entfernt die Instanz und **alles, was an
ihr hängt** (`InstancePurge`):

- die Instanz selbst, samt ihrer Tokens und Migrationseinträge (beides steht in ihrem Dokument)
- Nachrichten-Anmeldungen
- Signal-Anmeldungen
- Timer-Anmeldungen
- Benutzeraufgaben-Anmeldungen und mit ihnen
  - private Aufgabenentwürfe
  - Bearbeiterzustand der Human Tasks
  - Fälligkeiten
  - In-App-Meldungen samt Lesequittierungen
- die Human-Task-Historie (Auditspur der Aufgabenaktionen)
- die Engine-Ereignisspur (`RuntimeNodeEvents`, Grundlage des Laufzeitdiagramms)
- Aufträge an externe Worker (Service-Task-Jobs)
- KI-Läufe der Instanz, auch noch verleaste
- Idempotenzschlüssel, die auf diese Instanz zeigen, auch offene Reservierungen

Die Liste steht an **einer** Stelle im Code und gilt für beide Ablagen. Eine Datenart, die nur in
einem Adapter mitginge, bliebe in der anderen Installation unbemerkt liegen — genau der Datenrest,
den die Aufbewahrung verhindern soll.

Nicht gelöscht werden Definitionen, Formulare, Ordner und Verzeichnisdaten. Die Aufbewahrung von
Definitionen und Formularen ist ausdrücklich kein Teil dieses Bausteins.

### Ablage: PostgreSQL und Dateisystem

**PostgreSQL** löscht je Instanz in **einer Transaktion**: ganz oder gar nicht, kein halb
gelöschter Vorgang. Ein Fehler an einer Instanz rollt nur diese zurück; bereits gelöschte
Instanzen desselben Laufs bleiben gelöscht, die übrigen unberührt.

Die Anmeldungen an Benutzeraufgaben nehmen Entwürfe, Bearbeiterzustand, Fälligkeiten und
Meldungen über die vorhandenen `ON DELETE CASCADE`-Fremdschlüssel mit. Für Historie,
Ereignisspur, KI-Läufe und Idempotenzschlüssel gibt es bewusst **keine** neuen Fremdschlüssel auf
die Instanztabelle: Ein nachträgliches Cascade an einer Bestandstabelle scheitert bereits am
Anlegen, sobald darin eine Zeile auf eine längst entfernte Instanz zeigt (bei den
Idempotenzschlüsseln der Normalfall), und Historie und Ereignisspur sollen laut
`010_process_history_task_lifecycle.sql` und `012_runtime_node_events.sql` gerade *nicht*
unbemerkt mitgelöscht werden. Sie werden deshalb ausdrücklich und nachlesbar gelöscht. Migration:
`src/PostgreSqlStorageSystem/Migrations/017_instance_retention.sql` — sie legt nur die beiden
Indizes an, die das Löschen je Instanz braucht.

**Die Dateiablage kennt keine Transaktion.** Dort ist das Löschen ausdrücklich *best-effort*:
Bricht es mitten im Vorgang ab, fehlt hinterher Angehängtes und die Instanz steht noch — der
nächste Lauf räumt sie ab. Die Reihenfolge ist genau deshalb so gewählt: erst das Angehängte,
zuletzt die Instanz. Andersherum bliebe der Rest ohne Instanz liegen und niemand fände ihn
wieder. Zusätzlich lesen mehrere Datenarten dort ohne Sekundärindex den ganzen Ordner; das ist
für den Entwicklungsadapter vertretbar, für den produktiven Mehrprozessbetrieb bleibt PostgreSQL
der vorgesehene Weg.

### Diagnose und Protokoll

`GET /operations/diagnostics` enthält einen `retention`-Abschnitt: aktiv, Frist, Intervall,
Stapelgröße, Status, letzter Lauf, zuletzt und insgesamt gelöschte Anzahl, Zahl der erfolgreichen
und gescheiterten Läufe sowie die Fehlermeldung des letzten Laufs. Die Betriebsseite der Konsole
zeigt denselben Stand als Block „Aufbewahrung" und als Gesundheitskachel.

Ein gescheiterter Lauf bricht den Dienst **nicht** ab: Er wird protokolliert, erscheint in der
Diagnose, und der nächste Lauf arbeitet wieder. Andernfalls stünde die Aufbewahrung nach der
ersten kurzen Datenbankstörung bis zum nächsten Neustart still, ohne dass es auffiele. Ein
erfolgreicher Lauf löscht die Meldung des vorherigen.

Je Lauf mit Wirkung entsteht **eine** Logzeile mit der Anzahl gelöschter Instanzen — ohne
Kennungen, Workflownamen oder Personenbezug.

### Backups

Die Aufbewahrung löscht endgültig; es gibt weder Papierkorb noch Export vor dem Löschen.
**Ein Backup, das älter ist als die Frist, enthält die gelöschten Vorgänge weiterhin.** Wer die
Aufbewahrung aus Gründen der Datensparsamkeit einführt, muss die Aufbewahrungsdauer der Backups
mitbetrachten — sonst ist die Löschung nur in der laufenden Datenbank wirksam. Umgekehrt gilt:
Vor der erstmaligen Aktivierung auf einem gewachsenen Bestand gehört ein Backup, das man auch
wirklich zurückspielen kann.

## Instanzen migrieren

Ein Deployment verändert keine laufende Instanz. Wer laufende Instanzen einer älteren Version bewusst auf die deployte Version heben will, nutzt den Migrationsassistenten der Konsole: in der Instanzliste laufende Instanzen desselben Workflows und derselben Version ankreuzen und „Migrieren …" wählen, oder in der Instanzansicht „Migrieren …". Der Assistent prüft zuerst folgenlos (`POST /instance/migration/preview`), nennt je Instanz Hindernisse und Folgen — etwa einen verworfenen Aufgabenentwurf — und migriert erst nach ausdrücklicher Bestätigung (`POST /instance/migration`). Beides verlangt das Betriebsrecht. Nicht migrierbare Instanzen bleiben unverändert; jede Migration wird an der Instanz festgehalten und mit Instanz, Quell-/Zielversion und auslösender Person protokolliert. Regeln, Grenzen und Vertrag: [INSTANCE-MIGRATION.md](INSTANCE-MIGRATION.md).

## Instanzen anpassen

Wenn nicht die Version das Problem ist, sondern der Vorgang — ein Schritt wurde versehentlich abgeschlossen, ein Worker hängt an einem Knoten, eine Variable trägt einen falschen Wert —, setzt der Instanzeingriff eine laufende Instanz **innerhalb derselben Version** an eine andere Stelle. In der Instanzansicht führt „Instanz anpassen …" in einen Dialog: je wartendem Schritt „belassen" oder ein Zielknoten, dazu ein JSON-Feld für zu korrigierende Variablen und eine Checkliste für zu entfernende. Der Dialog prüft vor der Bestätigung folgenlos (`POST /instance/{id}/modification/preview`) und greift erst nach ausdrücklicher Bestätigung ein (`POST /instance/{id}/modification`). Beides verlangt das Betriebsrecht.

**Anders als die Migration entstehen dabei neue Aufgaben-IDs.** Der Eingriff zieht den Schritt zurück und lässt ihn am Ziel neu beginnen; die Aufgabe am verlassenen Knoten verschwindet samt Übernahme, Entwurf und Fristen, ein dortiger Worker-Auftrag verfällt. Der Trockenlauf kündigt jede dieser Folgen einzeln an. Jeder Eingriff wird an der Instanz festgehalten — mit Zeitpunkt, auslösender Person, den verschobenen Schritten und den Namen der geänderten Variablen, aber ohne deren Werte. Regeln, Grenzen und Vertrag: [INSTANCE-MODIFICATION.md](INSTANCE-MODIFICATION.md).

## Workflow starten

### Wiederholte HTTP-Aufrufe

Direkte Starts und Aufgabenabschlüsse können mit `Idempotency-Key` abgesichert werden.
Identische Wiederholungen liefern dasselbe Ergebnis; anderer Inhalt 409. Der Schlüssel
muss bereits beim ersten Versuch gesetzt sein und ist 1–200 sichtbare ASCII-Zeichen
lang. Abgeschlossene Ergebnisse sind sieben Tage gültig; offene Reservierungen mit
unklarem Ausgang werden nicht automatisch freigegeben. Details, PostgreSQL-Migration
und Grenzen:
[HTTP-Idempotenz](IDEMPOTENCY.md).


`POST /definition/meta/{definitionId}/instance` startet eine Instanz. Der Rumpf ist optional:

```json
{ "variables": { "antragsteller": "Christian" } }
```

Ohne Rumpf startet der Workflow wie bisher ohne Angaben. Trägt sein reines Startereignis ein
Startformular (`zeebe:formDefinition/@formKey`, siehe unten), verlangt die API das
`variables`-Objekt und antwortet sonst mit 400 und
`The workflow "…" requires its start form. Send the form data as "variables".` Ein leeres
Objekt `{}` wird anschließend wie jede andere Eingabe validiert.

Pflichtwerte, Typen, statische Auswahlwerte, deklarative Sichtbarkeits- und Datumsregeln
prüft der Server im [Formular-Prüfprofil](FORM-VALIDATION-PROFILE.md). Profil 2 ergänzt
die gebundene [Benutzer-/Gruppenauswahl](FORM-DIRECTORY-FIELD.md). Ungültige Eingaben
liefern `422 application/problem+json` mit feldbezogenen Codes. Nicht unterstützte
Geschäftsregeln blockieren das Deployment, statt nur im Browser zu gelten.
Die Konsole zeigt Serverfehler unter Erhalt der Eingaben an. Vollständige Form.io-
Kompatibilität und gemeinsame Client-/Server-Konformitätsvektoren stehen noch aus.

`GET /definition/meta/{definitionId}/start-form` liefert das Startformular als
`ApiStatusResult<FormDto>` — aufgelöst über die Kennung der deployten Version, damit auch ein
im Diagramm eingebettetes Formular gefunden wird. Ohne Startformular antwortet der Endpunkt
mit **204 No Content**; ein unbekannter Workflow mit 404, ein Workflow ohne deployte Version
oder mit einem nicht auflösbaren Form-Key mit 400.

Ein Startformular gilt nur am **reinen** Startereignis unmittelbar im Prozess. An einem
Timer-, Nachrichten- oder Signalstart wird ein `formDefinition` still übergangen: bpmn-js
behält die `extensionElements`, wenn man den Ereignistyp wechselt, und ein Modell soll dadurch
nicht unspeicherbar werden. Das Startereignis eines Subprozesses zählt ebenfalls nicht — es
startet den Subprozess und nie den Workflow. Der Start über `/message` bleibt unberührt.

Genau ein Startereignis eines Prozesses darf ein Formular tragen; bei mehreren wird der Start
abgelehnt, statt eines davon zu raten.

Der Rumpf wird auch bei einem Workflow **ohne** Startformular übernommen — so lässt sich ein
Workflow von außen mit Startvariablen anstoßen, ohne dass er dafür ein Formular braucht.

## Formulare im Workflow

Ab PR #181 erhalten **alle** beim Deployment referenzierten Start-/Aufgabenformulare
einen festen Snapshot an der Definitionsversion, auch externe Formulare ohne
Versionssuffix. Eine neue Formularfassung wirkt erst mit einem neuen Workflow-Deployment.
Umbenennen oder Wiederaktivieren einer bestehenden Workflow-Version bindet nicht neu.
Nicht auflösbare Referenzen verhindern die Aktivierung; die bisher aktive Fassung bleibt.

**Upgradehinweis:** Historische externe Referenzen werden niemals auf `latest`
geraten. Der PostgreSQL-Updateschritt ergänzt fehlende Snapshots automatisch, wenn
eine explizite Version oder genau eine Veröffentlichung eindeutig ist. Mehrdeutige
Zuordnungen stoppen die technische Vorprüfung; bereits bestehende Bindungen,
laufende Instanzen und veröffentlichte Originalformulare bleiben unverändert.
Eingebettete historische Formulare werden aus ihrer BPMN-Version gebunden.
Siehe [Formularbindungen](FORM-DEPLOYMENT-BINDINGS.md).

Ein Formular kann aus zwei Quellen kommen. Der Form-Key
(`zeebe:formDefinition/@formKey`) sagt, aus welcher — am User-Task wie am Startereignis:

| Form-Key | Herkunft |
|---|---|
| `Urlaubsantrag` bzw. `Urlaubsantrag:1.0` | Formularbestand — geteilt über Workflows hinweg, eigene Versionen |
| `camunda-forms:bpmn:Form_…` | im Workflow selbst, als `zeebe:userTaskForm` in den `extensionElements` des Prozesses |

Ein Formular im Workflow ist mit ihm versioniert: Eine neue Workflow-Version bringt ihr
eigenes Formular mit, laufende Instanzen behalten das ihre. `GET /usertask/{id}/form`
(und für das Startformular `GET /definition/meta/{id}/start-form`)
liest es aus dem Diagramm genau der Version, an der die Aufgabe hängt, und antwortet ohne
`formId` — es steht in keinem Bestand. Zeigt der Schlüssel auf eine Kennung, die der
Workflow nicht enthält, ist das ein Modellierungsfehler und kommt als 400 mit der
gesuchten Kennung zurück.

Das Präfix ist bewusst Camundas: Ein im Camunda Modeler erstelltes Diagramm mit
eingebettetem Formular läuft ohne Umbau.

## Formulare löschen

Die Formularpflege verwendet revisionierte Autorenentwürfe und eine ausdrückliche
Veröffentlichung. Betrieb, Konfliktvertrag, PostgreSQL-Migration und Grenzen der
Dateiablage beschreibt [Formularpflege](FORM-AUTHORING.md). Der kompatible
`POST /form`-Endpunkt veröffentlicht weiterhin direkt, prüft das Schema aber ebenfalls
serverseitig und überschreibt keine bestehende konkrete Version.

Vor einem Upgrade oder einer erneuten Veröffentlichung sollte ein Modellierer
`GET /form/compatibility?needsMigration=true` beziehungsweise den Filter „Migration“
in der Formularpflege prüfen. Die Antwort enthält absichtlich keine Schemas oder
Scriptinhalte. Lesefehler der Ablage sind als Betriebsstörung zu untersuchen; einzelne
Compilerfehler werden dagegen isoliert mit stabilen Codes gemeldet. Details:
[Formular-Kompatibilitätsinventar](FORM-COMPATIBILITY-INVENTORY.md).

Wiederverwendbare Komponenten werden im gemeinsamen Formularkatalog gepflegt. Autoren
wählen für eine Formular-Komponente ausschließlich eine konkrete veröffentlichte Fassung;
beim Formular-Publish erzeugt der Server daraus einen vollständigen, unabhängigen Snapshot.
Es gibt weder eine automatische `latest`-Auflösung noch eine Runtime-Abhängigkeit von der
Bibliothek. `/form-section` bleibt ausschließlich als kompatibler Adapter für bestehende
Integrationen erhalten. Vertrag und Migrationsdetails: [Formularbibliothek](FORM-SECTIONS.md).

`DELETE /form/meta/{formId}` entfernt ein Formular samt allen seinen Versionen. Der Aufruf verlangt die Modelliererrolle.

Braucht ein Workflow das Formular, antwortet die API mit 409 und nennt die betroffenen Workflows. Grund: Ein Formular wird über seinen *Namen* aufgelöst (`zeebe:formDefinition/@formKey`, wahlweise `Name:1.0`) oder über seine Kennung (`formId`). Wäre es weg, liefe jede Aufgabe dieses Schrittes in „No form named …" — und ein Startformular nähme dem Workflow den Start. Gezählt werden deshalb sowohl die menschlichen Aufgaben als auch die Startereignisse. Formulare, die im Workflow selbst liegen, stehen in keinem Bestand und sind hier deshalb nicht betroffen.

Geprüft werden zwei Dinge, und beide zählen:

- die **deployte** Fassung jedes Katalogeintrags — daraus entstehen künftige Instanzen;
- jede Fassung, auf der noch eine Instanz **läuft**. Wird eine Version abgelöst, die das Formular benutzt, warten ihre Instanzen weiter auf die Aufgabe.

Gesucht wird in allen Prozessen einer Definition, auch in Subprozessen. Ein Modell, das sich nicht lesen lässt, gilt als möglicher Benutzer und blockiert — im Zweifel zu löschen wäre die falsche Richtung.

Ein unbekanntes Formular antwortet mit 404, damit ein Löschen ins Leere nicht als Erfolg durchgeht.

## Health-Signale

Die Web-API stellt aktuell folgende Endpunkte bereit:

- `GET /health` – Liveness
- `GET /health/ready` – Readiness inkl. Storage-Prüfung
- `GET /operations/diagnostics` – Scheduler-Status, Storage-Snapshot, Instrumentierungsnamen, Zustand der mitgelieferten Konnektoren und aktive Observability-Konfiguration
- `GET /health/ready` – Readiness inkl. Storage-Prüfung und Migrationsstand
- `GET /operations/diagnostics` – Scheduler-Status, Storage-Snapshot, Instrumentierungsnamen und aktive Observability-Konfiguration

`GET /health/ready` liefert seit diesem Paket zusätzlich ein additives `details`-Objekt
(alle Felder sind optional, bestehende Auswerter bleiben gültig):

| Feld | Bedeutung |
|---|---|
| `details.storageProvider` | `Filesystem` oder `PostgreSQL (schema <name>)` |
| `details.migrationState` | `UpToDate`, `Pending`, `NotApplicable` (Dateiablage) oder `Unknown` |
| `details.pendingMigrationCount` | Zahl der noch nicht angewendeten Migrationen; `null` bei `Unknown` |
| `details.expectedMigrationVersion` | höchste in diesem Paket eingebettete Migrationsversion |
| `details.expressionEngine` | `Feel` (libfeelin in V8) oder `Simple` — siehe unten |

Der Migrationsstand wird mit der **Laufzeitverbindung** aus `<schema>.schema_migrations`
gelesen und ist bewusst fehlertolerant: Ist die Historie gerade nicht lesbar, meldet die
Probe `Unknown` und der Knoten bleibt bereit – die Ablage selbst hat oben ja geantwortet.
Die Laufzeitrolle braucht dafür `SELECT` auf `schema_migrations`; das Rollenskript
`deploy/postgresql/01-datenbank-und-rollen.sql` vergibt es über
`deploy/postgresql/02-laufzeitrechte.sql`, das auch nach jedem Restore läuft (siehe
„Sicherung und Wiederherstellung von PostgreSQL“). Installationen, deren Rollen
vor diesem Paket angelegt wurden, meldeten dauerhaft `Unknown` und holen das Recht einmalig
nach (als Superuser bzw. Migrationsrolle; alternativ `02-laufzeitrechte.sql` ausführen):

```sql
GRANT SELECT ON TABLE flowzer.schema_migrations TO <laufzeitrolle>;
```
`Pending` ist ebenfalls kein 503: Ein Replikat, das vor dem Migrationsschritt hochkommt,
soll sichtbar sein, nicht unsichtbar. Für ein Deployment-Gate ist deshalb `details`
auszuwerten, nicht der Statuscode. Die Antwort enthält keine Verbindungszeichenfolge und
keine Anmeldedaten.

### Ausdrücke: FEEL oder einfacher Handler

Bedingungen, Zuweisungen und Entscheidungstabellen rechnet Flowzer mit FEEL über libfeelin in
ClearScript V8. Fehlt die **native V8-Bibliothek der Plattform**, baut die Engine
stillschweigend den einfachen Ausdrucks-Handler: Die Installation startet, Prozesse laufen,
aber Bedingungen werden nach einer stark vereinfachten Regel ausgewertet — ein Zweig kann
damit anders entscheiden als im Modell gemeint, ohne dass irgendetwas fehlschlägt.

Sichtbar ist das an zwei Stellen: `GET /health/ready` meldet `details.expressionEngine`, und
`dotnet WebApiEngine.dll --check-config` führt den Bereich `Ausdruecke` und wertet `Simple`
als **Fehler**. Die mitgelieferten Images tragen die passende Bibliothek für ihre
Architektur; wer selbst baut, gibt beim Veröffentlichen `/p:FlowzerV8Native=<RID>` an
(`linux-x64` oder `linux-arm64`), sonst kommen alle Entwicklungsplattformen mit ins Paket.

### Architekturen

Die Images `flowzer-api` und `flowzer-console` erscheinen unter einem Tag als Manifest für
`linux/amd64` und `linux/arm64`; jeder Server zieht damit sein passendes Image. Gebaut wird
je Architektur auf einem eigenen Läufer, nicht emuliert.

Typische URLs lokal:

- [http://localhost:5182/health](http://localhost:5182/health)
- [http://localhost:5182/health/ready](http://localhost:5182/health/ready)
- [http://localhost:5182/operations/diagnostics](http://localhost:5182/operations/diagnostics)

Der Diagnose-Endpunkt ist bewusst **pragmatisch statt vollständig**. Er liefert aktuell:

- aktuellen Environment- und Zeitstempel
- Storage-Snapshot mit Definitionen, Formularen, Instanzen und offenen Subscriptions
- Timer-Scheduler-Status inkl. letztem Tick, Fehlerstatus und verarbeiteter Timerzahl
- Namen des lokalen `Meter`- und `ActivitySource`-Setups
- Snapshot, ob Console- und/oder OTLP-Exporter aktiviert sind
- redigierte OTLP-Endpunkt- und Header-Hinweise für Betriebsprüfungen
- eine Zeile je mitgeliefertem Konnektor (`connectors`) mit Zustand, letztem Lauf,
  verarbeiteten und fehlgeschlagenen Aufträgen seit dem Start und der letzten Meldung.
  Abgeschaltete Konnektoren stehen mit drin: „nicht aktiviert“ ist eine Aussage, „gar nicht
  aufgeführt“ wäre keine. Die Meldung ist immer ein vom Konnektor formulierter Text ohne
  Secrets und ohne Query-Teil der Adresse; rohe Ausnahmetexte bleiben im Log.
- ob der Prometheus-Scrape-Endpunkt offen ist und unter welchem Pfad

### Human-Task-Deadline-Scheduler

Der Deadline-Scheduler verarbeitet die serverseitig gebundenen Termine offener
Human Tasks. Er startet nach der Engine-Startup-Recovery, legt fehlende Deadline-Zeilen
für bestehende offene Aufgaben anhand des gespeicherten Token-Startzeitpunkts an und
arbeitet danach in konfigurierten Poll-Intervallen höchstens `BatchSize` Kandidaten ab.
Fällige Meilensteine werden nach einem Neustart nachgeholt; der persistierte
Meilenstein-Schlüssel verhindert doppelte Meldungen.

Die Konfiguration liegt in `src/WebApiEngine/appsettings.json` beziehungsweise in
Environment-Variablen:

| Schlüssel | Bedeutung |
| --- | --- |
| `UserTaskDeadlines__Enabled` | `true` aktiviert den Scheduler, `false` deaktiviert ihn |
| `UserTaskDeadlines__PollIntervalSeconds` | Poll-Intervall von 1 bis 3600 Sekunden |
| `UserTaskDeadlines__BatchSize` | maximal 1 bis 1000 Deadline-Kandidaten je Tick |
| `UserTaskDeadlines__PolicyVersion` | Version der gebundenen Reminder-/Eskalationsregeln |
| `UserTaskDeadlines__ReminderLeadTimes__0` usw. | ISO-8601-Vorlaufzeiten wie `P1D` oder `PT1H` |
| `UserTaskDeadlines__EscalationAfterDue` | ISO-8601-Dauer nach der Fälligkeit, mindestens `PT0S` |

Die Konfiguration wird beim Hoststart validiert. Eine ungültige Dauer, ein ungültiges
Intervall oder eine zu große Batch-Größe verhindert den Start statt einen teilweise
aktiven Scheduler zu erzeugen. Eine neue `PolicyVersion` verschiebt bereits gebundene
Termine nicht; sie ist nur für bewusst neue Regeln zu verwenden.

Der Scheduler erzeugt ausschließlich persistente In-App-Meldungen über
`GET /notifications` und `POST /notifications/{id}/read`. E-Mail, Push, Chat,
automatische Delegation und BPMN-Eskalationsereignisse gehören nicht zu diesem Slice.
Scheduler-Backfill, Tick-Erfolg und Tick-Fehler erscheinen derzeit im API-Log; ein
eigener Deadline-Diagnoseblock im Operations-Endpunkt ist noch nicht vorhanden.

PostgreSQL trägt den Fristendienst in mehreren API-Prozessen: Deadline-Fortschritt und
Benachrichtigungen werden in der bestehenden transaktionalen Engine-Grenze per Zeilensperre
auf der Aufgabe, Compare-and-swap und Unique-Deduplication geschrieben. Dass zwei
gleichzeitig laufende Fristendienste eine fällige Benachrichtigung genau einmal erzeugen,
ist unter [Mehrprozessbetrieb](#mehrprozessbetrieb) belegt. Die Dateiablage schützt nur
innerhalb eines API-Prozesses und bleibt ein Entwicklungsadapter. Die Migration liegt
unter `src/PostgreSqlStorageSystem/Migrations/008_user_task_deadlines.sql` und wird
wie alle Migrationen getrennt über `dotnet WebApiEngine.dll --migrate` angewendet.

Für lokale Prüfungen genügt die Default-Konfiguration. Nach einem Neustart sollten
die Logs `Bound schedules for ...` und bei fälligen Aufgaben `Created ... due
user-task notification(s).` zeigen. Bei einem dauerhaften Scheduler-Fehler bleibt
der Prozess selbst aktiv; der Logeintrag muss geprüft und die Ursache behoben werden.

## Lokaler Start ohne Docker

### Web-API

```bash
ASPNETCORE_ENVIRONMENT=Development \
FLOWZER_STORAGE_ROOT="$(pwd)/.data/flowzer-storage" \
dotnet run --project src/WebApiEngine/WebApiEngine.csproj \
  --configuration Release \
  --no-launch-profile \
  --urls http://localhost:5182
```

### Oberfläche

```bash
npm --prefix src/FlowzerConsole ci
npm --prefix src/FlowzerConsole run dev
```

Der Entwicklungsserver hört auf `http://localhost:5273` und leitet `/api` an die oben
gestartete API weiter. Ein anderes Ziel setzt `FLOWZER_API_URL`.

## Lokaler Start per Docker Compose

Für einen reproduzierbaren Entwicklungsstack liegt `compose.local.yml` im Repository-Root. Er startet nur die API.

### Starten

```bash
./scripts/local/start-stack.sh
```

Das Start-Skript wartet, bis die API ihren Health-Status erreicht hat. Die Oberfläche läuft daneben mit `npm --prefix src/FlowzerConsole run dev`.

Alternativ direkt:

```bash
docker compose -f compose.local.yml up -d --wait api
```

### Prüfen

```bash
./scripts/local/check-stack.sh
```

### Stoppen

```bash
./scripts/local/stop-stack.sh
```

## Runtime-nahe Containerbasis

Für lokale Release-Checks liegt zusätzlich `compose.runtime.yml` mit echten Runtime-Images und vorgeschaltetem Gateway im Repository-Root.

### Starten

```bash
./scripts/runtime/start-runtime-stack.sh
```

Das Skript baut API- und Konsolen-Images, startet anschließend den Gateway-Stack und wartet auf grüne Healthchecks. Der Runtime-Standard ist BFF; für einen Browser-Login muss vor dem Gateway ein TLS-terminierender Reverse Proxy stehen, weil die `__Host-`-Cookies immer `Secure` sind.

### Prüfen

```bash
./scripts/runtime/check-runtime-stack.sh
```

Typische URLs:

- [http://localhost:5288](http://localhost:5288)
- [http://localhost:5288/health](http://localhost:5288/health)
- [http://localhost:5288/health/ready](http://localhost:5288/health/ready)
- [http://localhost:5288/operations/diagnostics](http://localhost:5288/operations/diagnostics)

Bei Portkonflikten kann der Host-Port über `FLOWZER_RUNTIME_PORT` überschrieben werden. Das Gateway bindet sicherheitshalber nur an `${FLOWZER_RUNTIME_BIND_ADDRESS:-127.0.0.1}`; eine Öffnung ins Hostnetz setzt Firewall und einen vorgeschalteten TLS-Proxy voraus, der eingehende Forwarded-Header ersetzt. Der API-Container persistiert seinen Data-Protection-Keyring getrennt unter `.data/runtime-data-protection`; ihn nicht löschen oder mit der Konsole teilen. Für reine lokale HTTP-Prüfungen gemeinsam `FLOWZER_AUTH_SCHEME=None` und `FLOWZER_BFF_ENABLED=false` setzen; `JwtBearer` bleibt für direkte Bearer-Tests verfügbar.

### Stoppen

```bash
./scripts/runtime/stop-runtime-stack.sh
```

## Deployment über Coolify

Staging (`main`) und Produktion (`release`) rollen über `coolify-deploy.yml` aus; Umgebungen,
Workflows und Image-Tags stehen im README unter „Release und Deployment“, die
Coolify-Variablen im Runbook (Abschnitt 6b).

**Deploy-Lücke und Vorab-Pull (#367):** Coolify stoppt bei Compose-Anwendungen alle alten
Container, bevor es die Images zieht und `migrate` startet. Je Deployment sind daher ohne Vorab-Pull 10–20 s (mit Vorab-Pull entsprechend kürzer)
ohne API zu erwarten, kurzzeitig auch mit 503. Für die Produktion trägt jeder Stand auf
`release` zusätzlich das mitlaufende Tag `prod-next` (dasselbe Manifest wie `sha-<12 Zeichen>`);
der systemd-Timer `flowzer-prepull.timer` auf dem Produktionshost zieht `flowzer-api:prod-next` und
`flowzer-console:prod-next` minütlich ohne Neustart (Host-Teil in der internen Serverkonfiguration per Ansible),
und der Deploy-Job wartet vor dem Coolify-Aufruf 120 s (`prepull_wait_seconds`). Damit entfällt
die Pull-Zeit (beim Release am 24.09.2026 etwa 7 s) aus der Lücke. Ein fehlender oder verspäteter
Vorab-Pull bringt nur die alte Lücke zurück, kein Funktionsrisiko. Ein Rollback auf ein älteres
`sha-…`-Tag wird nicht vorab gezogen und bezahlt die Pull-Zeit weiter, sobald Coolify das Image
bei seiner täglichen Bereinigung um 00:00 entfernt hat.

## Storage- und Dateipfade

Der Compose- und Local-Run-Pfad nutzt bewusst denselben Storage-Ort:

```text
.data/flowzer-storage
```

Dadurch bleiben Definitionen, Instanzen, Subscriptions und Formulare lokal reproduzierbar an einer bekannten Stelle liegen.

Der runtime-nahe Stack nutzt bewusst einen separaten Pfad:

```text
.data/runtime-storage
```

Damit bleiben lokale Dev-Daten und runtime-nahe Containerdaten getrennt.

### Zulässige Katalog-Kennungen

Die Kennung eines Workflows (`definitionId`) wird in der Dateiablage Teil von Dateinamen. Sie
darf deshalb nicht leer sein, nicht `.` oder `..` lauten, kein `/`, `\` und keine Steuerzeichen
enthalten und höchstens 200 Zeichen lang sein. Alles andere bleibt erlaubt — vorhandene
Kataloge mit Leerzeichen oder Umlauten in der Kennung bleiben lesbar.

Geprüft wird an jedem Eingang: `POST /definition/meta` und `PUT /definition/meta` nehmen die
Kennung aus dem Rumpf, `POST /definition` und `POST /definition/deploy` aus dem hochgeladenen
BPMN-XML (`definitions/@id`). Eine unzulässige Kennung wird mit **400** und der Meldung
`"…" is not a valid definition id. …` abgelehnt; gespeichert wird nichts.

## Logs und Diagnose

### Request- und Scheduler-Diagnose

Die Web-API protokolliert zentrale Request- und Scheduler-Signale jetzt strukturierter:

- mutierende Requests sowie langsame oder fehlerhafte API-Aufrufe werden mit Statuscode, Dauer und `TraceId` geloggt
- der Timer-Scheduler meldet Start, Tick-Erfolg, Tick-Fehler und zuletzt verarbeitete Timer
- Health-Aufrufe bleiben bewusst aus dieser zusätzlichen Request-Protokollierung ausgenommen, damit die Logs nicht mit Probe-Traffic überlaufen

### Meter-, Activity- und Exporter-Namen

Für die optionale OpenTelemetry-Anbindung sind jetzt stabile lokale Namen vorhanden:

- `Meter`: `Flowzer.WebApi`
- `ActivitySource`: `Flowzer.WebApi`

### OpenTelemetry per Konfiguration aktivieren

Die Exporter bleiben standardmäßig bewusst **deaktiviert**, damit lokale Dev- und CI-Pfade unverändert klein bleiben.

Relevante Konfiguration in `src/WebApiEngine/appsettings.json`:

```json
"Observability": {
  "Enabled": false,
  "UseConsoleExporter": false,
  "OtlpEndpoint": "",
  "OtlpHeaders": "",
  "OtlpProtocol": "grpc",
  "ServiceName": "Flowzer.WebApi",
  "Prometheus": {
    "Enabled": false,
    "Path": "/metrics"
  }
}
```

Typische Overrides per Environment-Variablen:

```bash
Observability__Enabled=true
Observability__UseConsoleExporter=true
Observability__OtlpEndpoint=http://localhost:4318
Observability__OtlpProtocol=http/protobuf
```

Optional können zusätzlich Header für OTLP-Backends gesetzt werden:

```bash
Observability__OtlpHeaders='authorization=Bearer <token>'
```

`/operations/diagnostics` zeigt dann:

- ob Observability insgesamt aktiv ist
- ob Console-Exporter aktiv sind
- ob ein OTLP-Exporter aktiv ist
- welchen redigierten OTLP-Endpunkt die API nutzt
- welches Service-Name/-Version-Paar exportiert wird
- ob der Prometheus-Scrape-Endpunkt offen ist und unter welchem Pfad

Die OTLP-Konfiguration redigiert dabei Benutzerinformationen, Query-Parameter und Headerinhalte bewusst, damit der Diagnose-Endpunkt keine Secrets zurückspiegelt.

### Prometheus-Scrape-Endpunkt

Wer Prometheus und Grafana betreibt, braucht keinen OTLP-Collector dazwischen: Die API kann
ihre Metriken direkt zum Abholen anbieten.

```bash
Observability__Prometheus__Enabled=true
Observability__Prometheus__Path=/metrics
```

Der Scrape-Endpunkt ist ein **eigener** Schalter. Er braucht `Observability__Enabled` nicht:
Wer nur ihn setzt, bekommt Metriken und sonst nichts — keine Traces, keinen Console- und keinen
OTLP-Exporter. Umgekehrt lassen sich beide Wege kombinieren, dann bedienen sie dieselbe
Messreihe. Ohne den Schalter wird der Endpunkt gar nicht erst angelegt; der Pfad antwortet dann
wie jede unbekannte Adresse mit 404.

Ausgeliefert werden die Instrumente aus `Flowzer.WebApi` und die bereits registrierte
ASP.NET-Core-Instrumentierung. Prometheus schreibt Punkte als Unterstriche und hängt an Zähler
`_total` an; aus `flowzer.http.requests` wird also `flowzer_http_requests_total`, aus
`flowzer.timer.scheduler.ticks` entsprechend `flowzer_timer_scheduler_ticks_total`. Ein
Instrument taucht erst auf, wenn es mindestens einen Messwert bekommen hat.

#### Netzgrenze: nur im Containernetz, nie am öffentlichen Gateway

Prometheus bringt keine Sitzung mit. Der Endpunkt antwortet deshalb **ohne Anmeldung** und ohne
Anfragekontingent. Er gibt die Innenansicht der Installation preis — Instanzzahlen,
Fehlerquoten, Scheduler-Takt, Antwortzeiten je Route. Er darf ausschließlich aus dem
Containernetz erreichbar sein.

Konkret heißt das:

- Der API-Container veröffentlicht seinen Port nicht auf dem Host; erreichbar ist er nur unter
  `api:8080` im Compose-Netz. Prometheus gehört in dasselbe Netz.
- Das Konsolen-Gateway (`deploy/console/entrypoint.sh`) führt eine Liste der Pfade, die es an
  die API weiterreicht. `metrics` steht dort bewusst **nicht** drin und darf nicht ergänzt
  werden. `tests/ui-smoke/check-gateway-routes.sh` prüft das als Negativtest.
- `compose.runtime.yml` und `compose.coolify.yaml` reichen `FLOWZER_METRICS_ENABLED` und
  `FLOWZER_METRICS_PATH` an den API-Container durch. Am `deploy/nginx/runtime.conf` ist nichts
  zu tun: Das Runtime-Gateway reicht ohnehin nur an die Konsole weiter, und die Konsole
  beantwortet einen Aufruf von `/metrics` mit ihrer Startseite. Der Aufruf erreicht die API
  also gar nicht erst.
- Steht ein eigener Reverse Proxy davor, muss dessen Konfiguration denselben Pfad sperren.

Beispiel für `prometheus.yml`, wenn Prometheus im selben Compose-Netz läuft:

```yaml
scrape_configs:
  - job_name: flowzer-api
    metrics_path: /metrics
    static_configs:
      - targets: ['api:8080']
```

Ein abweichender Pfad (`Observability__Prometheus__Path`) wird auf die Form mit genau einem
führenden Schrägstrich normalisiert und muss in `metrics_path` genauso stehen. Ein Wert, der in
Wahrheit eine Adresse ist (`http://…`) oder einen Query-Teil enthält, bricht den Start ab,
statt den Endpunkt still an anderer Stelle zu öffnen.

Im Laufzeit-Stack reichen dafür die beiden Werte aus `.env` (siehe `.env.example`):
`FLOWZER_METRICS_ENABLED` und `FLOWZER_METRICS_PATH`. `compose.runtime.yml` setzt daraus
`Observability__Prometheus__Enabled` und `Observability__Prometheus__Path` im API-Container.

Die Scrape-Aufrufe selbst laufen durch dieselbe Request-Diagnose wie jeder andere Aufruf und
zählen damit in `flowzer_http_requests_total` mit.

Das verwendete Paket `OpenTelemetry.Exporter.Prometheus.AspNetCore` gibt es bisher nur als
Vorabversion (hier `1.18.0-beta.1`); eine stabile Fassung hat OpenTelemetry .NET nicht
veröffentlicht. Die Version gehört zur selben Freigabe wie die übrigen OpenTelemetry-Pakete des
Projekts.

### Container-Logs

```bash
docker compose -f compose.local.yml logs -f api

docker compose -f compose.runtime.yml logs -f api
docker compose -f compose.runtime.yml logs -f console
docker compose -f compose.runtime.yml logs -f gateway
```

### Lokale UI-Smokes gegen laufenden Stack

Wenn API und Konsole bereits laufen, können die Playwright-Smokes gezielt gegen den bestehenden Stack ausgeführt werden:

```bash
PLAYWRIGHT_SKIP_WEBSERVERS=1 \
FLOWZER_API_URL=http://localhost:5182 \
FLOWZER_CONSOLE_URL=http://localhost:5273 \
npm --prefix tests/ui-smoke run test
```

Der `npm test`-Pfad enthält zusätzlich den Prozesswächter für verwaiste `ms-playwright`-/`chrome-headless-shell`-Prozesse.

### BPMN-Fähigkeiten und Vorabprüfung

Modellieroberflächen können den installierten, hostneutralen Vertrag über
`GET /definition/capabilities` lesen und BPMN-XML ohne Speicherung mit
`POST /definition/validate` prüfen. Save und Deploy erzwingen denselben Vertrag erneut;
die Vorabprüfung darf deshalb nicht als alleinige Sicherheitsgrenze behandelt werden.
Ein `422` mit `code=bpmn.model.invalid` enthält nur Modellstruktur, stabile Fehlercodes
und eine Trace-ID, keine Prozessvariablen oder Secrets. Vertrag und Grenzen:
[Versionierter BPMN-Fähigkeitsvertrag](BPMN-CAPABILITIES.md).

Ohne diese Variablen startet Playwright API und Konsole selbst. Die Smokes laufen bewusst gegen
den Vite-Entwicklungsserver: Nur dort meldet die Konsole ohne Identity Provider einen
technischen Benutzer an; ein Produktionsbündel zeigte stattdessen die Anmeldeseite.

## Ablage: Dateisystem oder PostgreSQL

Abschnitt `Storage`:

| Schlüssel | Bedeutung |
|---|---|
| `Storage__Provider` | `Filesystem` (Default, JSON-Dateien unter `FLOWZER_STORAGE_ROOT`) oder `PostgreSql` |
| `Storage__PostgreSql__ConnectionString` | Laufzeitverbindung (Rolle ohne DDL) |
| `Storage__PostgreSql__MigrationConnectionString` | Verbindung mit DDL-Rechten für Migrationen; leer = Laufzeitverbindung |
| `Storage__PostgreSql__Schema` | Schema, Default `flowzer` |
| `Storage__PostgreSql__ApplyMigrationsOnStartup` | nur für einfache Umgebungen; produktiv läuft der Migrationsschritt getrennt |

PostgreSQL ist der Betriebspfad: Engine-Operationen (Deploy, Start, User-Task, Message, Timer, Abbruch) sowie das Speichern von Definitionen und Formularversionen laufen je in einer Datenbanktransaktion und werden atomar sichtbar; die übrigen Katalog- und Formular-Metadatenpfade schreiben je Aufruf in einer kurzen Transaktion. Die Dokumente werden mit derselben JSON-Serialisierung wie in der Dateiablage abgelegt; ein Wechsel zwischen beiden Ablagen ist damit ein reiner Kopiervorgang.

Private Aufgabenentwürfe verwenden in PostgreSQL einen atomaren Revisionsvergleich und
werden beim Entfernen der User-Task per Fremdschlüssel mitgelöscht. Die Dateiablage schützt
deren Revision nur innerhalb eines API-Prozesses und bleibt wie alle dateibasierten
Mutationen auf Entwicklung/Einzelprozess-Demos begrenzt. Vertrag, Rechte und Grenzen:
[Private Aufgabenentwürfe](USER-TASK-DRAFTS.md).

Formularabschnitte verwenden mit Migration `011_form_sections.sql` getrennte Tabellen
für Katalog, Entwurf und append-only Versionen. Eine Publikation bestimmt die Folgeversion,
fügt sie ein und entfernt den erwarteten Entwurf in derselben PostgreSQL-Transaktion.
Der Dateiadapter bietet hierfür ausschließlich prozesslokale Sperren.

Human-Task-Claims, Freigaben und Übergaben verwenden in PostgreSQL eine eigene
Lifecycle-Tabelle mit atomarem Revisionsvergleich. Zustand und Auditereignis werden in
derselben Transaktion geschrieben; beim Taskende wird nur der aktuelle Zustand kaskadiert,
die Auditspur bleibt erhalten. Die Dateiablage bietet dafür ebenfalls nur
Einzelprozessschutz und keinen Rollback über mehrere Dokumente. Vertrag und Grenzen:
[Human-Task-Lifecycle](HUMAN-TASK-LIFECYCLE.md).
Die indexierte, datensparsame Instanzabfrage ist unter
[Append-only Vorgangshistorie](PROCESS-HISTORY.md) dokumentiert.

KI-Läufe verwenden ab Migration `014_ai_runs.sql` eine eigene Tabelle. Prozessinstanz und
Token sind gemeinsam eindeutig; Zustandsrevision, Lease, Wiederaufnahmezeit und
Providerergebnis liegen in querybaren Spalten. PostgreSQL claimt Provider- und
Engine-Fortsetzungen atomar. Migration `015_ai_connection_revisions.sql` ergänzt die
unveränderliche Historie der beim Deployment gebundenen Verbindungsrevisionen. Der
Engine-Commit speichert Lauf, Instanz, Subscriptions und Historie in derselben Transaktion;
ein pro Instanz verwendeter PostgreSQL-Advisory-Lock verhindert verlorene Fortschritte bei
parallelen Mutationen. Alle Engine-Schreiber nehmen ihn vor weiteren Zeilensperren; reine
Instanzansichten bleiben davon getrennt. Ein Engine-Batch claimt höchstens ein KI-Ergebnis je
Instanz. Ein abgelaufener Claim nach bereits markiertem externem Aufruf wird
als unklarer Ausgang angehalten. `FileStorage/AiRuns` besitzt dagegen nur eine
prozesslokale Sperre und ist kein Mehrprozess- oder Rollbackversprechen.

Migrationen liegen eingebettet in `src/PostgreSqlStorageSystem/Migrations/NNN_name.sql` und werden mit

```bash
dotnet WebApiEngine.dll --migrate
```

genau einmal angewendet (Historie in `<schema>.schema_migrations`). Im Compose-Stack übernimmt das der Dienst `migrate` vor dem Start der API. Datenbank und Rollen legt `deploy/postgresql/01-datenbank-und-rollen.sql` einmalig an (Migrations- und Laufzeitrolle getrennt); die Rechte der Laufzeitrolle im Schema stehen in `deploy/postgresql/02-laufzeitrechte.sql`, das 01 einbindet (`\ir`, beide Dateien im selben Verzeichnis) und das nach einem Restore erneut läuft.

Der Migrationslauf ist **wiederholbar und nebenläufigkeitsfest**: `PostgreSqlMigrator.ApplyAsync`
öffnet **eine** Transaktion, nimmt darin zu Beginn **einen** transaktionsgebundenen
Advisory-Lock (`pg_advisory_xact_lock`) und wendet alle ausstehenden Migrationen in genau
dieser Transaktion an – je Migration ein Historieneintrag, bereits eingetragene Versionen
werden übersprungen. Der Lock gilt also je Lauf, nicht je Migrationsschritt, und endet erst
mit Commit oder Rollback; scheitert eine Migration, wird der ganze Lauf zurückgerollt und
das Schema bleibt auf dem vorherigen Stand. Zwei gleichzeitige `--migrate`-Läufe werden
dadurch serialisiert; genau einer wendet an, der andere findet alles vor. Belegt ist das
durch `MigrateArgument_ShouldBeIdempotentWhenRunTwice` und
`ConcurrentMigrationRuns_ShouldBeSerializedByTheAdvisoryLock`
(`src/WebApiEngine.Tests/PostgreSqlStorageIntegrationTest.UpgradeWithRunningInstances.cs`).
Nach dem Commit ergänzt `--migrate` in einer **zweiten, eigenen** Transaktion historische
Formularbindungen; diese nimmt keinen Advisory-Lock, sondern sperrt `definitions`,
`definition_binaries`, `forms` und `form_metadata` kurz im Modus `SHARE ROW EXCLUSIVE`
(Leser bleiben zugelassen, andere Schreiber warten).

**Scheitert `--migrate`**, endet der Prozess mit **Exit 1** und einer Fehlerzeile
(`fail: Migrations`) statt mit einer unbehandelten Ausnahme. Bei einer SQL-Migration nennt sie
Migration und Version, Ausnahmetyp und SQLSTATE, etwa `PostgreSQL migration
019_inbound_triggers (version 19) failed; … Npgsql.PostgresException (SqlState 42703): …`; der
Lauf ist dann zurückgerollt, `api` startet nicht (`service_completed_successfully`), und der
Rückweg ist das bisherige Image. Andere Fehler (Konfiguration, Verbindung,
Formularbindungs-Upgrade) meldet `Migration step failed: …`; was davor gelang, steht in den
Zeilen davor. Ein **Abbruch** ist kein Fehler: SIGTERM (etwa `docker stop`) oder SIGINT während
des Laufs bricht den Migrator ab, seine Transaktion wird verworfen, und `--migrate` endet mit
**Exit 130** und der Warnung `Migration run cancelled; the transaction was rolled back.`
Kurz: Exit 0 = Erfolg, 1 = Fehler, 130 = Abbruch. Das Formularbindungs-Upgrade nach dem Commit
der Migrationen beachtet den Abbruch nicht und läuft zu Ende. Belegt durch
`PostgreSqlStorageIntegrationTest.MigrationFailure.cs` und `MigrationCommandTest.cs`.

Nach den SQL-Migrationen führt `--migrate` (`FlowzerStorageExtensions.RunMigrationsAsync`) in
einer eigenen Transaktion das Formularbindungs-Upgrade aus (siehe „Update-Kompatibilität von
Formularen und Workflows“). Genau diesen Weg deckt der In-Process-Upgrade-Test
`Upgrade_ShouldKeepRunningInstancesUsableAcrossAllMigrations` mit wartender Aufgabe, wartendem
Auftrag und wartendem Timer ab – von Schemastand 012 (mit Deployments ohne Formularbindung) und
019 (Sprung der letzten produktiven Aktualisierung) –, und
`SchemaDrift_UpgradedSchemaShouldMatchFreshlyMigratedSchema`
(`PostgreSqlStorageIntegrationTest.SchemaDrift.cs`) belegt, dass ein von 012 aktualisiertes
Schema dieselben Tabellen, Spalten, Indizes, Constraints, Sequenzen, Typen, Routinen, Trigger,
Rechte, Kommentare und `schema_migrations`-Einträge hat wie ein frisch angelegtes.

Mit echten Images im Compose-Stack (`db`, `migrate`, `api` mit
`service_completed_successfully`) belegt der Upgrade-/Restore-Rig
`tests/upgrade-restore/run.sh` (CI-Job `upgrade_restore_rig`, kein Pflicht-Check) denselben
Weg: Image-Wechsel von Release #344 auf den aktuellen Stand (0 Migrationen, wartende Aufgabe,
Auftrag und Timer laufen weiter), Schemasprung 016 → aktuell über einen Klartext-Fixture
(Migrationen 17 bis 20, Laufzeitzustand unverändert) und eine an einer Kollision scheiternde
Migration: Historie, Schema und Instanzen bleiben unverändert, `api` startet nicht, und das
bisherige Image läuft ohne Restore weiter; `migrate` endet dabei von selbst mit Exit 1.
`migrate` und `api` laufen in `compose.coolify.yaml` mit `init: true`, ebenso `api` in
`compose.runtime.yml` (dort ohne `migrate`-Dienst): Ein Init-Prozess ist PID 1, leitet Signale
weiter und räumt Zombies ab. Bis #366 endete ein scheiterndes
`--migrate` als PID 1 mit einer unbehandelten Ausnahme, auf amd64 mit Exit 139, auf arm64 gar
nicht. Ergebnis und Befunde in
[docs/acceptance/upgrade-restore.md](acceptance/upgrade-restore.md).

## Konfigurationsprüfung: `--check-config`

```bash
dotnet WebApiEngine.dll --check-config
```

Das Argument baut denselben Host wie der normale Start – Optionsbindung und alle
`ValidateOnStart`-Validierungen laufen mit –, prüft danach aber nur und startet nichts.
Es wird kein Port belegt, keine Pipeline aufgebaut und kein Hintergrunddienst gestartet.
Geprüft wird je eine Zeile pro Bereich:

| Bereich | Was geprüft wird |
|---|---|
| Konfiguration | Bindung und Validierung aller Optionsabschnitte (Storage, Authentication, Ai, AiExecution, UserTaskDeadlines, IdentityDirectory) |
| Ablage | PostgreSQL: Verbindung mit der Laufzeitkennung und Existenz des Schemas. Dateiablage: Wurzelverzeichnis anlegbar und tatsächlich beschreibbar (Schreibprobe, kein Existenztest) |
| Migrationen | nur PostgreSQL: Migrationsstand über die **Migrationskennung**, gemeldet als „aktuell“ oder „n ausstehend“ samt Versionsnummern |
| Authentifizierung | gewähltes Schema; bei `JwtBearer`/`Bff` Namensauflösung des Authority-Hosts und ein **HTTP GET** auf `<authority>/.well-known/openid-configuration` – ohne Anmeldedaten. Aus dem Dokument werden nur `issuer` und `token_endpoint` gelesen und nicht protokolliert: Fehlt `issuer` oder `token_endpoint`, warnt die Zeile. Ein Issuer, der von der Authority abweicht, wird nur als Hinweis in der OK-Zeile genannt, weil zur Laufzeit der Issuer aus den Metadaten gilt (Entra `common`/`organizations`, Proxy). `RequireHttpsMetadata=false` erscheint als Zusatz im Hinweis, ohne den Zustand zu verschlechtern |
| Rollen | nur bei `JwtBearer`/`Bff`: `OK` mit den Namen von Zugangs-, Modeler-, Operator- und Worker-Rolle; `Warnung`, wenn `LegacyPermissiveRoles=true` gesetzt ist und Namen fehlen – die Zeile nennt die fehlenden Schlüssel, deren Fähigkeit dann jede angemeldete Person hat. Fehlen Namen ohne den Schalter, bricht schon die Optionsvalidierung mit einer benannten Fehlerzeile ab |
| Schluesselring | nur bei `Bff`: `Authentication:Bff:DataProtectionKeysPath` muss als Verzeichnis existieren (im Container das eingehängte Volume; die Prüfung legt nichts an, damit ein fehlendes Volume nicht verdeckt wird) und beschreibbar sein: eine zufällig benannte Probedatei `.flowzer-check-config-…` wird geschrieben und wieder gelöscht. Vorhandene Schlüssel werden weder gelesen noch ausgegeben. Den Check mit demselben Benutzer ausführen wie die API, sonst täuscht ein Lauf als root Schreibrechte vor |
| Webhook-Ziele | `ServiceTaskWebhooks`: aktiviert/abgeschaltet und die **Anzahl** freigegebener Ziele (keine Adressen) |
| KI-Datenfluss | `Ai`/`AiExecution`: Cloud-, Lokal- und Ausführungs-Opt-ins als Zusammenfassung |

Ausgegeben wird eine Tabelle aus `Bereich`, `Zustand` (`OK`/`Warnung`/`Fehler`) und
`Hinweis`. Die Ausgabe enthält **keine** Verbindungszeichenfolgen, Passwörter, Client-Secrets
oder Tokens; von der Datenbank erscheinen nur Host, Port, Datenbank- und Schemaname, von
den Webhook-Zielen nur deren Anzahl.

Exit-Codes:

| Code | Bedeutung |
|---|---|
| `0` | keine Beanstandungen |
| `1` | mindestens ein Fehler – die Installation ist nicht startbereit |
| `2` | nur Warnungen – Start möglich, die Hinweise gehören geklärt |

Abschnitte, die bereits beim Registrieren der Dienste validieren (`Storage`,
`Authentication`, `RateLimiting`/`Limits`, `ForwardedHeaders`, `Observability`), würden den
Host sonst abbrechen lassen, bevor überhaupt etwas geprüft ist. `--check-config` führt
dieselbe Registrierung deshalb vorab gegen eine Wegwerf-Sammlung aus und meldet den
fehlerhaften Abschnitt als benannte Zeile statt als rohe Ausnahme.

Als Warnung gelten unter anderem: ausstehende Migrationen, ein noch fehlendes Schema,
`Authentication:Scheme=None`, ein nicht erreichbarer Identity Provider, ein Discovery-Dokument
ohne `issuer` oder `token_endpoint` (ein abweichender Issuer ist nur ein Hinweis in der
OK-Zeile, etwa bei Entra `common` oder hinter einem Proxy), leere Rollennamen mit
`LegacyPermissiveRoles=true` und aktivierte Webhooks ohne freigegebenes Ziel. Als Fehler
gelten eine unbrauchbare oder nicht erreichbare Ablage, eine nicht lesbare
Migrationshistorie, ein nicht beschreibbarer BFF-Schlüsselring und jede fehlgeschlagene
Optionsvalidierung – dazu gehören leere privilegierte Rollennamen ohne den Legacy-Schalter.
`--check-config` prüft Erreichbarkeit und das Discovery-Dokument, nicht
Berechtigung: dass Client-Secret, Scopes und Audience zusammenpassen, zeigt erst eine echte
Anmeldung.

Beispiel:

```text
Bereich            Zustand  Hinweis
-----------------  -------  -------
Konfiguration      OK       Alle Optionsabschnitte gebunden und validiert.
Ablage             OK       PostgreSQL erreichbar (db:5432/flowzer), Schema flowzer vorhanden.
Migrationen        OK       aktuell (16 angewendet, hoechste Version 16).
Authentifizierung  OK       Schema Bff, Authority login.example.com antwortet auf die OIDC-Discovery; token_endpoint vorhanden, Issuer passt.
Rollen             OK       Zugang flowzer-access, Modeler flowzer-modeler, Operator flowzer-operator, Worker flowzer-worker.
Schluesselring     OK       Schluesselring beschreibbar: /var/lib/flowzer/data-protection
Webhook-Ziele      OK       aktiviert mit 1 freigegebenen Ziel(en), HTTP gesperrt.
KI-Datenfluss      OK       Cloud gesperrt, lokale Endpunkte gesperrt, Ausfuehrung aus.
```

## Sicherung und Wiederherstellung von PostgreSQL

`scripts/runtime/backup.sh` und `scripts/runtime/restore.sh` decken den Compose-Stack ab.
Zugangsdaten reisen nur über die Umgebung (`PGPASSWORD`/`~/.pgpass`), nie über die
Kommandozeile. Ablauf, Optionen und die Aufbewahrungsfrage stehen im
[Runbook](RUNBOOK-PILOT.md) unter „Backup und Restore“; hier die Zusicherungen im Überblick:

| Schritt | Zusicherung |
|---|---|
| Sicherung | `pg_dump -Fc` nur des Flowzer-Schemas, atomar über `<ts>.dump.tmp` und Umbenennen; vorher mit `pg_restore --list` geprüft; `<ts>.dump.sha256`; Dateiablage und Keyring als `<ts>-files.tgz` (mit Prüfsumme, absolute Quellverzeichnisse erlaubt); `<ts>.meta` mit Host, Datenbank, Schema, Server-, `pg_dump`- und App-Version, Migrationsstand und Quellpfaden. Ein gescheiterter Lauf hinterlässt keine halbe Datei, und die `.meta` entsteht nur, wenn alle Teile gelungen sind; eine nicht lesbare Migrationshistorie ist ein Fehler, kein leerer Wert |
| Vor dem Restore | Prüfsumme passt (fehlt sie: Warnung, mit `--require-checksum` Abbruch); Ziel ist nicht die Quelle laut `.meta` (sonst nur mit `--allow-same-database`, auch nicht mit `--force`); keine vorhandene Datei würde durch `--files` ersetzt (sonst nur mit `--overwrite-files`); Zielschema leer – eine vom Rollenskript vorab angelegte, leere `schema_migrations` zählt als leer |
| Restore | `pg_restore --single-transaction --exit-on-error --schema=<schema>`; das Schema selbst legt das Skript an bzw. behält das vom Rollenskript angelegte; `--force` verwirft es vorher per `DROP SCHEMA … CASCADE` |
| Nach dem Restore | `deploy/postgresql/02-laufzeitrechte.sql` mit der Migrationsverbindung (`--runtime-role`/`FLOWZER_RUNTIME_ROLE`), sonst Warnung mit Befehl; Abschlussprüfung: Migrationsstand = `.meta`, Laufzeitrolle mit `USAGE`, Datenrechten auf allen Tabellen und nur `SELECT` auf `schema_migrations` (optional echtes Lesen mit `FLOWZER_RUNTIME_PASSWORD`) |

Warum 02 nach jedem Restore: Schema-Rechte und Default-Privileges hängen am Schema-Objekt.
Praktisch geprüft (PostgreSQL 17): In eine mit 01 vorbereitete Datenbank verweigerte das
frühere `restore.sh` den Restore wegen der vorab angelegten `schema_migrations` („1 Tabelle“),
ein direktes `pg_restore` scheitert am vorhandenen Schema (`CREATE SCHEMA` im Dump);
`DROP SCHEMA … CASCADE` nimmt `USAGE` und die
Default-Privileges mit (danach „permission denied for schema“ für die Laufzeit); ein Restore
ins vorbereitete Schema gibt über die Default-Privileges auch `schema_migrations`
`INSERT/UPDATE/DELETE`. Belegt ist der Ablauf durch den Skripttest
`scripts/runtime/tests/backup-restore.test.sh` (CI-Job `backup_restore_scripts`, kein
Pflicht-Check); Ergebnis und Grenzen in [docs/acceptance/restore.md](acceptance/restore.md).
Über Paketstände hinweg und mit laufender API belegt der Upgrade-/Restore-Rig
(`tests/upgrade-restore/run.sh`, CI-Job `upgrade_restore_rig`) zusätzlich den Klon einer
Installation mit wartenden Instanzen in eine zweite Datenbank – Instanzliste, Zustände und
Zeilenzahlen aller Tabellen wie in der Quelle, `/health/ready` UpToDate, die Instanzen laufen im
Klon weiter – sowie Sicherung eines Stands 016, Restore und `--migrate` des aktuellen Pakets;
siehe [docs/acceptance/upgrade-restore.md](acceptance/upgrade-restore.md).

## Mehrprozessbetrieb

**Freigegeben — ausschließlich mit `Storage__Provider=PostgreSql` und unter den unten
genannten Bedingungen.** Mehrere API-Prozesse dürfen dasselbe Schema derselben Datenbank
bedienen; sie brauchen weder eine Rollenverteilung noch einen Leader, und jeder Prozess darf
seine Hintergrunddienste (Timer-Scheduler, Fristendienst, Worker-Benachrichtigung) laufen
lassen.

Die prozessweiten Sperren der API (`BpmnBusinessLogic`, `ServiceTaskJobService`) sind dabei
wirkungslos — sie schützen weiterhin nur den eigenen Prozess. Tragend sind die Sperren in der
Ablage: der Advisory-Lock je Instanz, den jeder Engine-Schreiber vor weiteren Zeilensperren
nimmt, der Advisory-Lock je Workflow-Kennung beim Speichern und Deployen einer Version,
Zeilensperren mit `FOR UPDATE`/`SKIP LOCKED` für Aufträge, Aufgaben, KI-Läufe und
fällige Start-Timer sowie Unique-Constraints und Revisionsvergleiche.

### Was belegt ist

Nachgewiesen durch `src/WebApiEngine.Tests/MultiProcessConcurrencyTest.cs` und
`MultiProcessConcurrencyTest.Lifecycle.cs`: zwei vollständig getrennte API-Hosts mit eigenem
DI-Container gegen einen PostgreSQL-Container, je Invariante 20 Runden.

| Invariante | Ergebnis |
|---|---|
| Auftragsvergabe (`POST /job/fetch`) von beiden Hosts | jeder Auftrag geht an genau einen Host |
| Abschluss gegen Fehlschlag desselben Auftrags | genau einer gewinnt, der andere bekommt 409/404; kein Auftrag steht danach wieder in der Warteschlange |
| Aufgabenabschluss auf beiden Hosts | genau ein Erfolg, genau ein Folge-Token |
| Nachricht an ein wartendes Catch-Event | genau einmal bedient; der zweite Aufruf findet keine Anmeldung mehr |
| Fälliger Start-Timer | genau eine Instanz, auch mit zwei laufenden Schedulern (Poll-Intervall 1 s) |
| Fälliger Intermediate-Timer | Token läuft genau einmal weiter |
| Fristendienst auf beiden Hosts | fällige Benachrichtigung entsteht genau einmal |
| Instanzabbruch gegen Aufgabenabschluss | genau ein Eingriff gewinnt; abgebrochen ohne Folge-Token oder abgeschlossen, nie beides |
| Deployment desselben Workflows von beiden Hosts | genau eine deployte Version, keine Version ohne BPMN, gebundene Formulare vollständig |
| Instanzmigration gegen Aufgabenabschluss | kein Token geht verloren; die Aufgabe wartet genau einmal weiter oder ist genau einmal abgeschlossen |

### Was weiterhin nicht gilt

- **Dateiablage bleibt Einzelprozess.** `Storage__Provider=Filesystem` kennt weder
  Transaktionen noch Datenbanksperren; mehrere API-Prozesse auf derselben Ablage sind
  unverändert nicht unterstützt und auch nicht getestet.
- **Schemamigration genau einmal.** `dotnet WebApiEngine.dll --migrate` läuft als eigener
  Schritt vor dem Start der Replikate, nicht in jedem Prozess. `ApplyMigrationsOnStartup`
  darf im Mehrprozessbetrieb nicht gesetzt sein; der Migrator nimmt zwar einen Advisory-Lock,
  aber ein Replikat soll nicht auf die Migration eines anderen warten.
- **Nachrichten-Startereignisse sind nicht idempotent.** Zwei gleichzeitige `POST /message`
  auf ein Start-Ereignis erzeugen zwei Instanzen. Das ist der Vertrag des Endpunkts und keine
  Mehrprozesslücke — er kennt bislang keinen `Idempotency-Key`. Wer genau einen Start braucht,
  benutzt `POST /definition/meta/{id}/instance` mit `Idempotency-Key`.
- **Kein Lastnachweis.** Belegt sind Korrektheitsinvarianten unter Konkurrenz, keine
  Durchsatz- oder Latenzzahlen. Der Compose-Stack skaliert die API weiterhin nicht.
- **Keine Aussage für Drittadapter.** Eine externe `IStorageSystem`-Implementierung ohne
  Datenbanksperren fällt auf die Standardimplementierungen zurück und ist damit
  Einzelprozess.

### Betriebsregeln

1. Migration einmal ausführen, danach alle Replikate starten.
2. Alle Replikate zeigen auf dieselbe Datenbank **und** dasselbe Schema.
3. Der Verbindungspool je Replikat bleibt unter der Verbindungsgrenze der Laufzeitrolle
   (`Maximum Pool Size`, Default hier 20) — sonst landet eine Lastspitze in
   „too many connections for role" statt in der Warteschlange.
4. Poll-Intervalle der Hintergrunddienste müssen nicht versetzt werden; gleichzeitige
   Durchgänge sind der getestete Normalfall.

## Recovery- und Backup-Hinweise für die dateibasierte Persistenz

Die dateibasierte Persistenz ist die maßgebliche lokale Entwicklungsquelle. Für Diagnose,
Backup und Restore von Einzelprozess-Demos gelten deshalb ein paar einfache Regeln:

### Nebenläufigkeit

Die Ablage kennt keine Transaktionen. Die Web-API serialisiert deshalb alle Engine-Mutationen (Deploy, Start, User-Task, Message, Timer) über eine prozessweite Sperre, schreibt Dateien atomar (Temporärdatei plus Umbenennen) und toleriert beim Lesen parallel gelöschte Dateien. Das macht einen **einzelnen API-Prozess** robust. Mehrere API-Instanzen auf derselben Ablage werden nicht unterstützt.

### Relevante Verzeichnisse

- lokale Dev-/Compose-Daten: `.data/flowzer-storage`
- runtime-nahe Containerdaten: `.data/runtime-storage`
- Deadline-/Notification-Daten liegen darunter in `FileStorage/UserTaskDeadlines` und `FileStorage/UserTaskNotifications`.
- persistente KI-Laufzustände liegen darunter in `FileStorage/AiRuns`.
- historische KI-Verbindungsrevisionen liegen unter `FileStorage/AiConnections/History`.

### Sicheres Backup

Am zuverlässigsten ist ein Backup bei gestopptem Stack oder zumindest ohne parallele Schreiblast:

```bash
./scripts/local/stop-stack.sh
tar -czf flowzer-storage-backup.tgz .data/flowzer-storage
```

Für den runtime-nahen Stack entsprechend:

```bash
./scripts/runtime/stop-runtime-stack.sh
tar -czf flowzer-runtime-storage-backup.tgz .data/runtime-storage
```

### Restore

1. Stack stoppen
2. Zielverzeichnis leeren oder ersetzen
3. Backup entpacken
4. Stack neu starten
5. `/health/ready` und `/operations/diagnostics` prüfen

Beispiel lokal:

```bash
rm -rf .data/flowzer-storage
mkdir -p .data
tar -xzf flowzer-storage-backup.tgz -C .data
./scripts/local/start-stack.sh
```

### Sinnvolle Recovery-Checks nach einem Restore

- `/health/ready` liefert `Healthy`
- `/operations/diagnostics` zeigt plausible Definitionen-, Instanz- und Timer-Zahlen
- UI-Smokes gegen den laufenden Stack laufen ohne fatale Requests
- Timer-Scheduler steht nicht dauerhaft auf `Faulted`

## Bewusst noch offen

### Instanzdaten und Rollen

`Roles:Operator` muss für produktive Installationen explizit auf eine eng vergebene
Rolle gesetzt werden: Eine leere Fähigkeitsrolle ist nur mit
`LegacyPermissiveRoles=true` zulässig und dann permissiv.
Die neuen Instanzansichten in PR #179 liefern ohne diese Rolle nur eine Übersicht
für den authentifizierten Initiator oder einen aktuell berechtigten Bearbeiter.
Technische Subscription-Routen und Tokenscopes bleiben der Diagnose vorbehalten.
Historische `variables.UserId`-Werte werden nicht als Besitznachweis übernommen.
Siehe [Instanzrechte](INSTANCE-ACCESS.md), insbesondere Grenzen der Formularprojektion.

### Noch fehlende Betriebspakete

Folgende Betriebsaspekte sind mit diesem Paket **noch nicht abgeschlossen**:

- strukturierte Produktions-Logformate über die Standard-Konsole hinaus
- vollständige Dashboard-/Collector-Landschaft rund um die jetzt vorhandenen OTLP-Hooks
- vollständige produktionsnahe Reverse-Proxy-/TLS- und Secret-Store-Automatisierung
- Wiederanlauf-, Rotation- und Restore-Übungen für den persistenten BFF-Keyring: Dass
  `restore.sh` die Keyring-Dateien unverändert zurückspielt, belegt der Skripttest; dass
  bestehende Sitzungen danach gültig bleiben, ist nicht geübt
- eine Störungshistorie, die das Ende eines Auftrags überdauert: `retryHistory` verschwindet
  mit dem abgeschlossenen Auftrag, dauerhaft bleibt nur der Logeintrag. Dafür braucht es einen
  eigenen, instanzgebundenen Ereignistyp mit eigener Aufbewahrungsregel
- ein Zähler der tatsächlich verbrauchten Versuche eines Auftrags; heute steht nur fest, wie
  viele verbleiben und wie oft von Hand freigegeben wurde
- Point-in-Time-Recovery sowie automatisierte Aufbewahrung und Vernichtung von
  Sicherungen: `scripts/runtime/backup.sh` erzeugt Momentaufnahmen, plant und räumt
  aber nichts. Zeitplan und Frist bleiben beim Datenbankbetrieb der Installation (#325).
- Rückweg nach **erfolgreicher** Migration: Ob ein bisheriges Image auf dem bereits
  migrierten Schema weiterläuft, ist nicht geprüft; dokumentierter Rückweg bleibt der Restore.
  Den Upgrade- und Restore-Nachweis über Paketstände hinweg (Image-Wechsel, Schemasprung 016 →
  aktuell, scheiternde Migration, Klon und Sicherung eines älteren Stands mit laufenden
  Instanzen) liefert seit R2b der Rig in `tests/upgrade-restore/`
  ([Abnahme](acceptance/upgrade-restore.md)); Verzeichnisse, Idempotenzeinträge und KI-Läufe
  enthält sein Datenbestand nicht

## Sinnvolle nächste Ausbauschritte

1. Reverse-Proxy-/Gateway-Konfiguration für echte Zielumgebungen weiter härten
2. Collector-, Dashboard- und Alerting-Pfade auf Basis der jetzt vorhandenen Exporter ergänzen
3. Secret-/Konfigurationsstory für Nicht-Entwicklungsumgebungen schärfen
4. Reverse-Proxy-/TLS-Härtung und Backup-Automatisierung vertiefen

### Diagramme älterer API-/Importmodelle

Fehlen BPMN-DI-Koordinaten vollständig, erzeugt die Konsole für kleine Einzelprozesse
(maximal 1 MB XML / 500 XML-Kindelemente im Prozess) automatisch eine Anordnung.
Dabei werden ausschließlich Diagrammdaten übernommen, keine fachlichen Elemente
oder unbekannten Erweiterungen aus der Layouter-Serialisierung. Vorhandene
Positionen bleiben unverändert. Kollaborationen und größere Modelle benötigen
weiterhin importierte Diagrammkoordinaten. Die automatische Anordnung ist keine
Ausführbarkeitsprüfung und keine Änderung der laufenden Definition.
