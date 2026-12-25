# Service-Tasks: Vertrag für externe Worker

**Stand:** 19. September 2026

Die Engine führt Service-Tasks nicht selbst aus. Sie hätte dafür Netzwerkzugriff, Zugangsdaten und eine eigene Wiederholungslogik nötig, und jede fachliche Anbindung würde in der Engine landen. Stattdessen wird jeder wartende Service-Task ein **Auftrag**, den ein eigener Dienst holt, abarbeitet und zurückmeldet.

## Wie ein Auftrag entsteht

Erreicht ein Token einen Service-Task, entsteht ein Auftrag mit dem Typ aus `zeebe:taskDefinition/@type`. Der Auftrag trägt Prozess, Instanz, Token und die Werte, mit denen der Worker arbeiten soll. Er verschwindet, sobald er zurückgemeldet wurde oder sein Token nicht mehr wartet.

```xml
<bpmn:serviceTask id="ServiceTask_1" name="Zahlung auslösen">
  <bpmn:extensionElements>
    <zeebe:taskDefinition type="zahlung" retries="3" />
  </bpmn:extensionElements>
</bpmn:serviceTask>
```

Ohne `retries` bekommt der Auftrag einen Versuch. Zeebe erlaubt dort auch einen
FEEL-Ausdruck; der lässt sich beim Einlesen des Modells nicht auflösen und zählt deshalb
wie „ohne Angabe".

### Was im Auftrag steht

Ohne weitere Angabe bekommt der Worker **alle Prozessvariablen**. Das ist bequem und für
den Anfang richtig — es heißt aber auch, dass der Dienst, der nur eine Abwesenheit in ein
Fremdsystem einträgt, den ganzen Vorgang mitliest, Freitextfelder eingeschlossen.

Deklariert der Task Eingaben, bekommt der Worker genau diese und sonst nichts:

```xml
<bpmn:serviceTask id="ServiceTask_1" name="Vertretung prüfen">
  <bpmn:extensionElements>
    <zeebe:taskDefinition type="urlaub-vertretung-pruefen" />
    <zeebe:ioMapping>
      <zeebe:input source="=vertretung" target="nameDerVertretung" />
      <zeebe:input source="=von" target="von" />
      <zeebe:input source="=bis" target="bis" />
    </zeebe:ioMapping>
  </bpmn:extensionElements>
</bpmn:serviceTask>
```

`source` ist ein Ausdruck und braucht das führende `=`; ohne das steht der Name selbst als
Festwert im Auftrag. Für Anbindungen an Fremdsysteme ist die Deklaration der bessere Weg:
Sie ist am Modell ablesbar und begrenzt, was das Haus verlässt.

## Mitgelieferte Worker

Für zwei häufige Fälle muss kein eigener Dienst gebaut werden: Flowzer bringt einen
HTTP-Konnektor (`flowzer:http`) und einen E-Mail-Konnektor (`flowzer:email`) mit. Sie laufen
im API-Prozess, sind aber keine Ausnahme von diesem Vertrag: Sie holen ihre Aufträge über
dieselbe Vergabe, halten dieselbe Sperre, verlängern dieselbe Lease und melden über dieselben
drei Wege zurück. Beide sind standardmäßig aus und rufen ohne ausdrückliche Freigabeliste
nichts auf. Eingaben, Ergebnisse, Secrets und Fehlerabbildung stehen in
[CONNECTORS.md](CONNECTORS.md).

Wer Aufträge mit n8n bearbeiten möchte, nutzt den
[n8n-Baustein](../packages/n8n-nodes-flowzer/README.md). Er ist ein externer Worker nach genau
diesem Vertrag.

## Abholen und zurückmelden

Die Worker-Endpunkte unter `/job` verlangen die Rolle **Worker** (`Authentication__JwtBearer__Roles__Worker`). Ein Auftrag enthält die Eingabewerte des Prozessschritts; wer nur Aufgaben bearbeitet, soll deswegen nicht die Eingaben aller Service-Tasks lesen können. `GET /job`, die Webhook-Verwaltung und `POST /job/{jobId}/retry` sind dagegen Betriebssachen und verlangen die Betriebsrolle.

Die Sperre gehört der angemeldeten Person zusammen mit ihrer Worker-Kennung, nicht der Kennung allein. Eine geratene Kennung genügt deshalb nicht, um fremde Aufträge zurückzumelden.

Bearbeiten mehrere Prozesse oder Ausführungen Aufträge desselben Typs, braucht jeder Abruf eine **eigene** `workerId`, etwa eine frische UUID. Teilen sie sich eine Kennung, kann eine verspätete Rückmeldung einen Auftrag abschließen, den nach Ablauf der Frist bereits die nächste Ausführung übernommen hat. Der n8n-Baustein macht das von selbst.

**Aufträge übernehmen**

```http
POST /job/fetch
{ "type": "zahlung", "workerId": "zahlungsdienst-1", "maxJobs": 10, "lockSeconds": 300 }
```

Die Antwort enthält die übernommenen Aufträge. Jeder gehört für `lockSeconds` diesem Worker; ein zweiter Worker bekommt ihn in dieser Zeit nicht. Läuft die Frist ab, ohne dass zurückgemeldet wurde, wird der Auftrag wieder vergeben. Ein abgestürzter Worker blockiert die Instanz damit nicht dauerhaft.

**Lease eines laufenden Auftrags verlängern**

```http
POST /job/{jobId}/lease
{ "workerId": "zahlungsdienst-1", "lockSeconds": 300 }
```

Ein länger laufender Worker sendet diesen Heartbeat rechtzeitig vor Ablauf. Die Dauer wird
vom Serverzeitpunkt gerechnet und ist wie beim Abholen auf 1 bis 3.600 Sekunden begrenzt.
Die Antwort enthält `jobId` und den tatsächlich gespeicherten UTC-Ablaufzeitpunkt
`lockedUntil`; eine bereits länger gültige Lease wird nicht verkürzt. Worker-ID und
authentifizierte Person müssen mit dem aktuellen Lease-Inhaber übereinstimmen.

Eine abgelaufene Lease lässt sich nicht wiederbeleben: Der Heartbeat antwortet mit `409`,
und der Worker muss den Auftrag wieder regulär abholen. PostgreSQL verbindet Besitzerprüfung,
Ablaufprüfung und Aktualisierung in einem Statement. Damit kann auch bei mehreren API-Prozessen
kein verspäteter Heartbeat die zwischenzeitlich einem anderen Worker gegebene Lease überschreiben.
Die Dateiablage serialisiert diese Operation nur innerhalb eines API-Prozesses und bleibt ein
Entwicklungsweg.

**Ergebnis melden**

```http
POST /job/{jobId}/complete
{ "workerId": "zahlungsdienst-1", "variables": { "belegNummer": "R-2026-118" } }
```

Der Prozess läuft weiter, die Werte stehen den folgenden Schritten zur Verfügung.

**Fehlschlag melden**

```http
POST /job/{jobId}/fail
{ "workerId": "zahlungsdienst-1", "errorMessage": "Endpunkt nicht erreichbar", "retryBackoffSeconds": 30 }
```

Bleiben Versuche übrig, wird der Auftrag nach der Wartezeit wieder vergeben. Ist der letzte verbraucht, bleibt er liegen und wartet auf einen Eingriff, statt still zu verschwinden. `GET /job` zeigt alle Aufträge samt Zustand; der Endpunkt verlangt die Betriebsrolle.

**Einen liegen gebliebenen Auftrag wieder freigeben**

```http
POST /job/{jobId}/retry
{ "retries": 2, "variables": { "iban": "DE02120300000000202051" } }
```

Dieser Endpunkt verlangt die **Betriebsrolle** statt der Worker-Rolle: Ihn ruft nicht der Worker, sondern der Betrieb — meist aus dem Störungszentrum der Konsole.

Für Worker-Autoren zählt vor allem die Semantik der Eingaben: Die mitgegebenen `variables` werden in die vorhandenen Eingaben des Auftrags **hineingemischt**. Genannte Felder werden überschrieben, ungenannte bleiben stehen. Beim nächsten `POST /job/fetch` bekommt der Worker den Auftrag also mit den korrigierten Werten — er muss dafür nichts Besonderes tun, aber er darf sich auch nicht darauf verlassen, dass ein Auftrag mit derselben `jobId` dieselben Eingaben trägt wie beim letzten Mal. Wer Eingaben zwischenspeichert, muss sie bei jedem Abholen neu lesen.

`lastErrorMessage` bleibt als Verlauf stehen, `retries` wird gesetzt, eine Wartezeit entfällt. Ein Auftrag, der noch Versuche hat oder gerade einem Worker gehört, antwortet mit `409`; ein unbekannter oder verwaister mit `404`. Jede Freigabe wird am Auftrag protokolliert (`retryHistory`: Zeitpunkt, Benutzerkennung, Versuche und die **Namen** der korrigierten Felder, nie deren Werte). Begriff, Vertrag und Grenzen: [OPERATIONS.md, Abschnitt „Störungen"](OPERATIONS.md#störungen).

**Fachlichen Fehler melden**

```http
POST /job/{jobId}/throw-error
{ "workerId": "zahlungsdienst-1", "errorCode": "BONITAET",
  "errorMessage": "Score zu niedrig", "variables": { "score": 412 } }
```

Das ist etwas anderes als `fail`: `fail` meldet, dass die Arbeit technisch nicht geklappt hat und
noch einmal versucht werden soll. `throw-error` meldet ein gültiges fachliches Ergebnis, das im
Modell einen eigenen Weg hat. `errorCode` ist Pflicht und darf nicht leer sein; fehlt er,
antwortet die API mit `400` und Problem Details. Lease-, Besitz- und 409-Regeln sind dieselben
wie beim Abschluss, und der Endpunkt verlangt dieselbe Worker-Rolle.

Die Engine löst den Fehler auf BPMN-Ebene auf: Zuerst greift ein Error-Boundary-Event am
Service-Task, dann eines an einem umschließenden Subprozess; erreicht der Fehler die
Prozessebene ungefangen, endet die Instanz als `Failed` mit einer Begründung der Form
`Unhandled BPMN error 'BONITAET' at 'ServiceTask_1'.`. Fängt ein Boundary, wird die Aufgabe
unterbrochen — mit ihr verschwinden auch ihre übrigen Boundary-Subscriptions — und die
mitgegebenen `variables` stehen auf dem Fehlerpfad im Prozesskontext.

Der Auftrag ist danach abgeschlossen und wird nicht erneut vergeben. Er trägt Code und Meldung
noch in `lastErrorMessage`, bevor er mit dem nicht mehr wartenden Service-Task aus der
Auftragsliste verschwindet — genauso wie ein regulär abgeschlossener Auftrag.

Meldet ein Worker zurück oder verlängert eine Lease, die ihm nicht mehr gehört, antwortet die
API mit 409. Das passiert, wenn seine Frist abgelaufen war oder inzwischen ein anderer Worker
übernommen hat. Zwei Ergebnisse für denselben Token würden den Prozess doppelt weiterführen.

## Benachrichtigung statt Nachfragen

Ein Worker, der nicht regelmäßig fragen möchte, meldet eine Adresse an:

```http
POST /job/webhook
{ "type": "zahlung", "url": "https://zahlungsdienst.example/flowzer", "secret": "…" }
```

Liegt ein Auftrag dieses Typs frei, ruft Flowzer die Adresse einmal je Auftrag auf — auch wieder, wenn er nach einem Fehlschlag, einer abgelaufenen Frist oder einer Freigabe von Hand erneut frei ist:

```json
{ "event": "service-task.available", "jobId": "…", "type": "zahlung",
  "processInstanceId": "…", "createdAt": "2026-09-05T12:00:00Z" }
```

Die Benachrichtigung enthält bewusst keine Prozessdaten. Sie sagt nur, dass Arbeit vorliegt; geholt und zurückgemeldet wird über dieselben Endpunkte wie oben, mit Anmeldung. Ist ein `secret` hinterlegt, trägt der Aufruf den Header `X-Flowzer-Signature` mit `sha256=<HMAC-SHA256 über den Nachrichtentext>`. Der Worker bildet dieselbe Signatur und erkennt daran, dass die Benachrichtigung von dieser Installation stammt. Eine erneute Anmeldung ohne `secret` lässt das bestehende unverändert; `GET /job/webhook` liefert es nicht zurück, ein Lesen-und-Zurückschreiben würde die Signatur sonst still abschalten.

Weiterleitungen folgt die Engine nicht, und ein Ziel, das auf eine interne Adresse auflöst (Loopback, private Netze, Link-Local einschließlich der Metadatendienste), wird abgelehnt. Ohne diese Prüfungen wäre eine Anmeldung ein Weg, die Engine das eigene Netz von innen aufrufen zu lassen.

Nach `MaxConsecutiveFailures` Fehlversuchen in Folge wird eine Adresse nicht mehr benachrichtigt. `GET /job/webhook` zeigt Zustand und letzten Fehler; das Geheimnis wird nie zurückgeliefert.

## Konfiguration

| Einstellung | Bedeutung |
| --- | --- |
| `ServiceTaskWebhooks__Enabled` | Default `true`; schaltet die Benachrichtigung ab, das Abholen bleibt |
| `ServiceTaskWebhooks__AllowedHosts__0` | Freigegebene Zieladresse, optional mit führendem `*.` für eine Domain. **Ohne Eintrag wird keine Anmeldung angenommen** |
| `ServiceTaskWebhooks__AllowHttp` | Default `false`; nur für Worker ohne TLS im selben Netz |
| `ServiceTaskWebhooks__TimeoutSeconds` | Default 10 |
| `ServiceTaskWebhooks__PollIntervalSeconds` | Default 5; wie oft nach freien Aufträgen gesehen wird |
| `ServiceTaskWebhooks__MaxConsecutiveFailures` | Default 10; gezählt werden Durchgänge, nicht einzelne Aufträge |
| `Authentication__JwtBearer__Roles__Worker` | Rolle für die Worker-Endpunkte unter `/job`; Pflicht bei aktiver Authentifizierung. Leer nur mit `Authentication__JwtBearer__LegacyPermissiveRoles=true`, dann für alle Zugelassenen offen |

Die leere Freigabeliste ist Absicht: Eine Webhook-Anmeldung ist eine Aufforderung an die Engine, eine fremde Adresse aufzurufen. Ohne ausdrückliche Freigabe nimmt sie keine an.

## Was noch fehlt

- ~~Ein Auftrag ohne verbleibende Versuche bleibt liegen; einen Endpunkt, ihn erneut freizugeben, gibt es noch nicht.~~ Erledigt mit `POST /job/{jobId}/retry` und dem Störungszentrum der Konsole.
- Die Spur der Freigaben lebt am Auftrag und verschwindet mit ihm, sobald er abgeschlossen ist;
  dauerhaft bleibt nur der Logeintrag. Eine instanzweite Störungshistorie braucht einen eigenen
  Ereignistyp.
- Die Engine zählt nicht, wie viele Versuche ein Auftrag insgesamt verbraucht hat — nur, wie
  viele verbleiben und wie oft von Hand freigegeben wurde.
- ~~Fehler eines Workers führen nicht zu einem BPMN-Fehlerereignis.~~ Erledigt mit
  `POST /job/{jobId}/throw-error` und der Error-Semantik des Fähigkeitsvertrags 5.
- Escalation-Ereignisse und Kompensation bleiben offen: Ein Worker kann einen Fehler werfen,
  aber keine Eskalation. Error-Start-Events in Event-Subprozessen gibt es ebenfalls noch nicht.
- `throw-error` verwirft die mitgegebenen `variables`, wenn niemand den Fehler fängt: Ohne
  Fehlerpfad gibt es keinen Knoten, an dem sie in den Prozesskontext gehören.
