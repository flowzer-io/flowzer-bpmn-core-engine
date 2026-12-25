import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { test } from 'node:test';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '../..');
const roles = {
  Authentication__JwtBearer__RequiredRole: ['FLOWZER_AUTH_REQUIRED_ROLE', 'flowzer-access'],
  Authentication__JwtBearer__Roles__Modeler: ['FLOWZER_AUTH_ROLE_MODELER', 'flowzer-modeler'],
  Authentication__JwtBearer__Roles__Operator: ['FLOWZER_AUTH_ROLE_OPERATOR', 'flowzer-operator'],
  Authentication__JwtBearer__Roles__Worker: ['FLOWZER_AUTH_ROLE_WORKER', 'flowzer-worker'],
};
const aiFlags = {
  Ai__AllowCloudProviders: 'FLOWZER_AI_ALLOW_CLOUD_PROVIDERS',
  Ai__AllowLocalEndpoints: 'FLOWZER_AI_ALLOW_LOCAL_ENDPOINTS',
  AiExecution__Enabled: 'FLOWZER_AI_EXECUTION_ENABLED',
};
const connectorFlags = {
  Connectors__Http__Enabled: 'FLOWZER_CONNECTOR_HTTP_ENABLED',
  Connectors__Email__Enabled: 'FLOWZER_CONNECTOR_EMAIL_ENABLED',
};

/** Echte Compose-Interpolation, aber ohne Daemon, .env oder geerbte Produktivkonfiguration. */
function configuration(file, overrides = {}, sharedEnvFile) {
  // Diese Coolify-Erweiterung ist keine Docker-Compose-Eigenschaft. Nur sie entfernen;
  // alle sicherheitsrelevanten Werte bleiben unverändert im tatsächlichen Parser.
  let source = readFileSync(resolve(root, file), 'utf8')
    .replace(/^\s+exclude_from_hc: true\s*$/gm, '');
  // Coolify ergänzt in verarbeiteten Stacks dieselbe env_file an allen Diensten.
  // Der Test bildet genau diese zusätzliche Vererbung nach, ohne echte Secrets zu lesen.
  if (sharedEnvFile) source = source.replace(/^  (migrate|api|console):$/gm,
    (line) => `${line}\n    env_file: [${JSON.stringify(sharedEnvFile)}]`);
  const env = {
    PATH: process.env.PATH,
    HOME: process.env.HOME,
    FLOWZER_AUTH_AUTHORITY: 'https://issuer.example.invalid',
    FLOWZER_AUTH_AUDIENCE: 'test-api',
    STORAGE_CONNECTION_STRING: 'synthetic-test-configuration',
    STORAGE_MIGRATION_CONNECTION_STRING: 'synthetic-migration-configuration',
    ...overrides,
  };
  function compose(input, flags = []) {
    return execFileSync('docker', [
      'compose', '--project-directory', root, '--project-name', 'flowzer-contract-test',
      '--env-file', '/dev/null', '-f', '-', 'config', ...flags, '--format', 'json',
    ], { input, encoding: 'utf8', env });
  }
  if (sharedEnvFile) {
    // Relevante Coolify-Parser-Semantik, kein vollständiger Nachbau: referenzierte
    // Aliase werden zusätzlich injiziert, leere Werte aus der Konfiguration ersetzt.
    // Quelle: coollabsio/coolify, bootstrap/helpers/parsers.php, applicationParser.
    const parsed = JSON.parse(compose(source, ['--no-interpolate', '--no-env-resolution']));
    for (const service of Object.values(parsed.services)) {
      for (const [key, value] of Object.entries(service.environment)) {
        const reference = typeof value === 'string' && value.match(/^\$\{([A-Z_]+)(?::[-?].*)?\}$/);
        if (reference && reference[1] !== key && Object.hasOwn(overrides, reference[1])) {
          service.environment[reference[1]] = overrides[reference[1]];
        }
      }
      for (const [key, value] of Object.entries(service.environment)) {
        if (value === '' && overrides[key]) service.environment[key] = overrides[key];
      }
    }
    source = JSON.stringify(parsed);
  }
  const json = compose(source);
  return JSON.parse(json).services;
}

for (const file of ['compose.runtime.yml', 'compose.coolify.yaml']) {
  // Testzweck: Fehlende oder leere Rollenkonfiguration darf in den Installationsvorlagen
  // niemals zur historischen rollenlosen Modeler-/Operator-/Worker-Freigabe werden.
  test(`${file}: sichere Rollen auch bei leeren Umgebungswerten`, () => {
    for (const overrides of [{}, Object.fromEntries(Object.values(roles).map(([name]) => [name, '']))]) {
      const api = configuration(file, overrides).api.environment;
      for (const [key, [, expected]] of Object.entries(roles)) assert.equal(api[key], expected, key);
    }
  });

  // Testzweck: Bestehende Installationen dürfen ihre ausdrücklich zugeordneten Rollennamen
  // weiter benutzen; die sicheren Defaults überschreiben keine nichtleeren Angaben.
  test(`${file}: explizite Rollen bleiben konfigurierbar`, () => {
    const custom = Object.fromEntries(Object.values(roles).map(([name]) => [name, `custom-${name}`]));
    const api = configuration(file, custom).api.environment;
    for (const [key, [name]] of Object.entries(roles)) assert.equal(api[key], custom[name], key);
  });

  // Testzweck: Provider-Ausführung und Datenfluss sind getrennte, standardmäßig gesperrte
  // Opt-ins. Die Compose-Verträge müssen eine bewusste Aktivierung tatsächlich weiterreichen.
  test(`${file}: KI bleibt aus und lässt sich ausdrücklich aktivieren`, () => {
    const disabled = configuration(file).api.environment;
    for (const key of Object.keys(aiFlags)) assert.equal(disabled[key], 'false', key);
    const enabled = configuration(file, {
      ...Object.fromEntries(Object.values(aiFlags).map((name) => [name, 'true'])),
      FLOWZER_AUTH_ROLE_AI_CONNECTION_USER: 'ai-use',
      FLOWZER_AUTH_ROLE_AI_CONNECTION_MANAGER: 'ai-manage',
    }).api.environment;
    for (const key of Object.keys(aiFlags)) assert.equal(enabled[key], 'true', key);
    assert.equal(enabled.Authentication__JwtBearer__Roles__AiConnectionUser, 'ai-use');
    assert.equal(enabled.Authentication__JwtBearer__Roles__AiConnectionManager, 'ai-manage');
  });

  // Testzweck: Der Provider-Logout setzt eine Registrierung beim Identity Provider voraus und
  // bleibt deshalb standardmäßig aus; eine ausdrückliche Angabe samt Pfad wird weitergereicht.
  test(`${file}: Provider-Logout bleibt aus und lässt sich ausdrücklich aktivieren`, () => {
    const disabled = configuration(file).api.environment;
    assert.equal(disabled.Authentication__Bff__ProviderLogout, 'false');
    assert.equal(disabled.Authentication__Bff__PostLogoutPath, '/');
    const enabled = configuration(file, {
      FLOWZER_BFF_PROVIDER_LOGOUT: 'true',
      FLOWZER_BFF_POST_LOGOUT_PATH: '/abgemeldet',
    }).api.environment;
    assert.equal(enabled.Authentication__Bff__ProviderLogout, 'true');
    assert.equal(enabled.Authentication__Bff__PostLogoutPath, '/abgemeldet');
  });

  // Testzweck: Die mitgelieferten Konnektoren sind eingebaute Worker mit Aussenwirkung —
  // HTTP-Aufrufe und E-Mail-Versand. Im Compose-Stack müssen sie standardmäßig aus sein und
  // ohne Freigabeliste bleiben; erst eine ausdrückliche Angabe schaltet sie ein.
  test(`${file}: Konnektoren bleiben aus und ohne Freigabeliste`, () => {
    const disabled = configuration(file).api.environment;
    for (const key of Object.keys(connectorFlags)) assert.equal(disabled[key], 'false', key);
    assert.equal(disabled.Connectors__Http__AllowedHosts__0, '');
    assert.equal(disabled.Connectors__Email__AllowedRecipientDomains__0, '');
    // Nur der Name des Secrets gehört in den Stack; der Wert wird zur Laufzeit injiziert.
    assert.equal(disabled.Connectors__SecretEnvironmentVariablePrefix, 'FLOWZER_CONNECTOR_SECRET_');
    assert.equal(disabled.Connectors__Email__Smtp__PasswordSecretName, '');

    const enabled = configuration(file, {
      ...Object.fromEntries(Object.values(connectorFlags).map((name) => [name, 'true'])),
      FLOWZER_CONNECTOR_HTTP_ALLOWED_HOSTS: 'api.example.invalid',
      FLOWZER_CONNECTOR_EMAIL_ALLOWED_DOMAINS: 'maass.it',
      FLOWZER_CONNECTOR_SMTP_HOST: 'smtp.example.invalid',
    }).api.environment;
    for (const key of Object.keys(connectorFlags)) assert.equal(enabled[key], 'true', key);
    assert.equal(enabled.Connectors__Http__AllowedHosts__0, 'api.example.invalid');
    assert.equal(enabled.Connectors__Email__AllowedRecipientDomains__0, 'maass.it');
    assert.equal(enabled.Connectors__Email__Smtp__Host, 'smtp.example.invalid');
  });

  // Testzweck: Die Formulareinbettung bleibt standardmäßig zu. Eine Aktivierung muss API und
  // Konsole dieselben Origins geben, sonst bleibt /embed.html zu oder die API lehnt ab.
  test(`${file}: Formulareinbettung bleibt aus und erreicht API und Konsole gemeinsam`, () => {
    const disabled = configuration(file);
    assert.equal(disabled.api.environment.FormEmbedding__Enabled, 'false');
    assert.equal(disabled.console.environment.FLOWZER_EMBED_API_ORIGIN, '');
    assert.equal(disabled.console.environment.FLOWZER_EMBED_HOST_ORIGINS, '');

    const { api, console } = configuration(file, {
      FLOWZER_EMBED_ENABLED: 'true',
      FLOWZER_EMBED_API_ORIGIN: 'https://flowzer.example.invalid',
      FLOWZER_EMBED_HOST_ORIGINS: 'https://host.example.invalid',
    });
    assert.equal(api.environment.FormEmbedding__Enabled, 'true');
    assert.equal(api.environment.FormEmbedding__PublicOrigin, 'https://flowzer.example.invalid');
    assert.equal(api.environment.FormEmbedding__AllowedHostOrigins__0, 'https://host.example.invalid');
    assert.equal(console.environment.FLOWZER_EMBED_API_ORIGIN, 'https://flowzer.example.invalid');
    assert.equal(console.environment.FLOWZER_EMBED_HOST_ORIGINS, 'https://host.example.invalid');
  });
}

// Testzweck: migrate und api laufen mit einem Init-Prozess als PID 1 (`init: true`). Ohne ihn
// ist dotnet selbst PID 1, und ein Abbruch der Laufzeit endet nicht sauber (amd64 Exit 139,
// arm64 hängt; #366). compose.runtime.yml hat keinen migrate-Dienst.
test('Compose-Vorlagen: migrate und api laufen mit init', () => {
  const coolify = configuration('compose.coolify.yaml');
  assert.equal(coolify.migrate.init, true, 'compose.coolify.yaml: migrate');
  assert.equal(coolify.api.init, true, 'compose.coolify.yaml: api');
  const runtime = configuration('compose.runtime.yml');
  assert.equal(runtime.migrate, undefined, 'compose.runtime.yml: kein migrate-Dienst');
  assert.equal(runtime.api.init, true, 'compose.runtime.yml: api');
});

// Testzweck: Coolifys Parser plus gemeinsame env_file dürfen keine rohen Secrets in
// fachfremde Dienste tragen; explizite Konfigurationszuordnungen müssen weiterhin funktionieren.
test('compose.coolify.yaml: gemeinsame env_file wahrt die Secret-Grenzen aller Dienste', () => {
  const directory = mkdtempSync(resolve(tmpdir(), 'flowzer-compose-isolation-'));
  const secrets = {
    STORAGE_CONNECTION_STRING: 'synthetic-runtime',
    STORAGE_MIGRATION_CONNECTION_STRING: 'synthetic-migration',
    FLOWZER_BFF_CLIENT_SECRET: 'synthetic-bff',
    FLOWZER_DIRECTORY_CLIENT_SECRET: 'synthetic-directory',
  };
  try {
    const sharedEnvFile = resolve(directory, 'synthetic.env');
    writeFileSync(sharedEnvFile, Object.entries(secrets).map(([key, value]) => `${key}=${value}`).join('\n'), { mode: 0o600 });
    const services = configuration('compose.coolify.yaml', secrets, sharedEnvFile);
    for (const [name, service] of Object.entries(services)) {
      const allowed = name === 'api'
        ? ['STORAGE_CONNECTION_STRING', 'FLOWZER_BFF_CLIENT_SECRET', 'FLOWZER_DIRECTORY_CLIENT_SECRET']
        : name === 'migrate' ? ['STORAGE_MIGRATION_CONNECTION_STRING'] : [];
      for (const key of Object.keys(secrets)) {
        assert.equal(service.environment[key], allowed.includes(key) ? secrets[key] : '__FLOWZER_NOT_FOR_THIS_SERVICE__', `${name}: ${key}`);
      }
    }
    const api = services.api.environment;
    assert.equal(api.Storage__PostgreSql__ConnectionString, secrets.STORAGE_CONNECTION_STRING);
    assert.equal(api.Authentication__Bff__ClientSecret, secrets.FLOWZER_BFF_CLIENT_SECRET);
    assert.equal(api.IdentityDirectory__ClientSecret, secrets.FLOWZER_DIRECTORY_CLIENT_SECRET);
    assert.equal(api.Storage__PostgreSql__MigrationConnectionString, undefined);
    const migration = services.migrate.environment;
    assert.equal(migration.Storage__PostgreSql__ConnectionString, secrets.STORAGE_MIGRATION_CONNECTION_STRING);
    assert.equal(migration.Storage__PostgreSql__MigrationConnectionString, secrets.STORAGE_MIGRATION_CONNECTION_STRING);
    for (const key of ['Authentication__Bff__ClientSecret', 'IdentityDirectory__ClientSecret']) {
      assert.equal(migration[key], undefined);
      assert.equal(services.console.environment[key], undefined);
    }
    assert.equal(services.console.environment.Storage__PostgreSql__ConnectionString, undefined);
    assert.equal(services.console.environment.Storage__PostgreSql__MigrationConnectionString, undefined);
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});
