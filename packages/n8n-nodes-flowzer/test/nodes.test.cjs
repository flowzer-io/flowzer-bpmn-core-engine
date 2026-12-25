const assert = require('node:assert/strict');
const { test, mock } = require('node:test');
const { Flowzer } = require('../dist/nodes/Flowzer/Flowzer.node');
const { FlowzerTrigger } = require('../dist/nodes/Flowzer/FlowzerTrigger.node');

const ok = (result) => ({ statusCode: 200, body: { successful: true, result } });
const gone = { statusCode: 404, body: { successful: false, errorMessage: 'The job was not found.' } };
const settled = () => new Promise(setImmediate);

/** Kleiner n8n-Kontext: `respond` beantwortet jede Anfrage an Flowzer. */
function context(respond, parameters = {}, extra = {}) {
  const requests = [];
  return {
    requests,
    executions: [],
    getCredentials: async () => ({ baseUrl: 'https://flowzer.example.com/' }),
    getNode: () => ({ name: 'Flowzer' }),
    getNodeParameter: (name) => parameters[name],
    getMode: () => 'trigger',
    logger: { warn(message) { this.log.push(message); }, log: [] },
    emit(data, _response, done) { this.executions.push({ job: data[0][0].json, done }); },
    helpers: {
      createDeferredPromise: () => Promise.withResolvers(),
      httpRequestWithAuthentication: async (credential, options) => {
        assert.equal(credential, 'flowzerOAuth2Api');
        const path = options.url.replace('https://flowzer.example.com/job/', '');
        requests.push([path, options.body]);
        return respond(path, options.body);
      },
    },
    ...extra,
  };
}

/** Startet den Trigger mit einer Warteschlange und liefert die Meldungen zu den Aufträgen. */
async function subscribe(t, queue, { maxParallelJobs = 5, report = () => ok() } = {}) {
  mock.timers.enable({ apis: ['setTimeout', 'setInterval'] });
  t.after(() => mock.timers.reset());
  const trigger = context(
    (path, body) => (path === 'fetch'
      ? ok(queue.splice(0, body.maxJobs).map((id) => ({ id, lockedBy: body.workerId })))
      : report(path)),
    { jobType: ' zahlung ', maxParallelJobs },
  );
  const { closeFunction } = await new FlowzerTrigger().trigger.call(trigger);
  t.after(closeFunction);
  return { trigger, closeFunction, reports: () => trigger.requests.filter(([path]) => path !== 'fetch') };
}

// Testzweck: Abschluss und BPMN-Fehler gehen mit der Kennung der Vergabe an den richtigen Endpunkt.
test('Flowzer node reports results and BPMN errors', async () => {
  const items = [{ json: { beleg: 'R-1' } }];
  const run = async (parameters) => {
    const node = context(() => ok(), { job: { id: 'j1', lockedBy: 'w1' }, variables: { beleg: 'R-1' }, ...parameters }, { getInputData: () => items });
    assert.deepEqual(await new Flowzer().execute.call(node), [items]);
    return node.requests;
  };
  assert.deepEqual(await run({ operation: 'complete' }),
    [['j1/complete', { workerId: 'w1', variables: { beleg: 'R-1' } }]]);
  assert.deepEqual(await run({ operation: 'throw-error', errorCode: 'BONITAET', errorMessage: 'zu niedrig' }),
    [['j1/throw-error', { workerId: 'w1', variables: { beleg: 'R-1' }, errorCode: 'BONITAET', errorMessage: 'zu niedrig' }]]);
});

// Testzweck: Mehrere Elemente, Fehlerantworten und fremde Antworten werden nicht als Erfolg gewertet.
test('Flowzer node rejects several items and failed responses', async () => {
  const run = (response, items = [{ json: {} }]) => {
    const node = context(() => response, { operation: 'complete', job: { id: 'j1' }, variables: {} }, { getInputData: () => items });
    return new Flowzer().execute.call(node);
  };
  await assert.rejects(run(ok(), [{ json: {} }, { json: {} }]), /exactly one result/);
  await assert.rejects(run(gone), /HTTP 404.*not found/);
  await assert.rejects(run({ statusCode: 200, body: '<html>' }), /and the Flowzer URL/);
});

// Testzweck: Es laufen nie mehr Ausführungen als erlaubt; nach einem Ende folgt der nächste Auftrag.
test('trigger limits parallel jobs', async (t) => {
  const { trigger } = await subscribe(t, ['j1', 'j2', 'j3'], { maxParallelJobs: 2 });
  const [[, { workerId, ...fetch }]] = trigger.requests;
  assert.deepEqual(fetch, { type: 'zahlung', maxJobs: 2, lockSeconds: 300 });
  mock.timers.tick(5_000);
  await settled();
  assert.deepEqual(trigger.executions.map(({ job }) => job.id), ['j1', 'j2']);

  trigger.executions[0].done.resolve({ status: 'success', data: { resultData: {} } });
  await settled();
  mock.timers.tick(5_000);
  await settled();
  assert.deepEqual(trigger.executions.map(({ job }) => job.id), ['j1', 'j2', 'j3']);
  // Jede Vergabe hat eine eigene Kennung, damit alte Ausführungen neue Vergaben nicht berühren.
  assert.notEqual(trigger.requests.at(-1)[1].workerId, workerId);
});

// Testzweck: Nach dem Deaktivieren holt der Trigger nichts mehr, hält aber die Sperre laufender Aufträge.
test('deactivated trigger keeps the lease of running jobs', async (t) => {
  const { trigger, closeFunction, reports } = await subscribe(t, ['j1', 'j2'], { maxParallelJobs: 1 });
  await closeFunction();
  mock.timers.tick(60_000);
  await settled();
  const [{ job }] = trigger.executions;
  assert.deepEqual(reports(), [['j1/lease', { workerId: job.lockedBy, lockSeconds: 300 }]]);
  assert.equal(trigger.requests.length, 2);
});

// Testzweck: Kommt die Antwort eines Abrufs erst nach dem Deaktivieren, startet keine Ausführung mehr.
test('deactivated trigger ignores a late response', async (t) => {
  const queue = [];
  const { trigger, closeFunction } = await subscribe(t, queue);
  queue.push('j1');
  mock.timers.tick(5_000);
  await closeFunction();
  await settled();
  assert.equal(queue.length, 0);
  assert.equal(trigger.executions.length, 0);
});

// Testzweck: Hat der Workflow den Auftrag abgeschlossen, endet die Verlängerung ohne Warnung.
test('trigger stops renewing a finished job', async (t) => {
  const { trigger, reports } = await subscribe(t, ['j1'], { report: () => gone });
  mock.timers.tick(60_000);
  await settled();
  mock.timers.tick(60_000);
  await settled();
  assert.deepEqual(reports().map(([path]) => path), ['j1/lease']);
  assert.deepEqual(trigger.logger.log, []);
});

// Testzweck: Fehler verbrauchen einen Versuch; ein Ende ohne Rückmeldung wird sofort zur Störung.
test('trigger reports how an execution failed', async (t) => {
  const { trigger, reports } = await subscribe(t, ['j1', 'j2', 'j3', 'j4', 'j5']);
  const [error, waiting, canceled, rejected, lost] = trigger.executions.map(({ done }) => done);
  error.resolve({ status: 'error', data: { resultData: { error: { message: 'kaputt' } } } });
  waiting.resolve({ status: 'waiting', data: { resultData: {} } });
  canceled.resolve({ status: 'canceled', data: { resultData: {} } });
  rejected.reject(new Error('stopped'));
  lost.resolve(undefined);
  await settled();
  const workerId = trigger.executions[0].job.lockedBy;
  assert.deepEqual(Object.fromEntries(reports()), {
    'j1/fail': { workerId, errorMessage: 'n8n: kaputt' },
    'j2/fail': { workerId, errorMessage: 'n8n: workflow ended (waiting) without completing the job', retries: 0 },
    'j3/fail': { workerId, errorMessage: 'n8n: execution canceled' },
    'j4/fail': { workerId, errorMessage: 'n8n: stopped' },
    'j5/fail': { workerId, errorMessage: 'n8n: execution ended without a result' },
  });
});

// Testzweck: Ein Fehler beim Aktivieren wird sichtbar, ein späterer Ausfall unterbricht das Abonnement nicht.
test('trigger surfaces activation errors and survives outages', async (t) => {
  const refused = context(() => ({ statusCode: 403 }), { jobType: 'x', maxParallelJobs: 1 });
  await assert.rejects(new FlowzerTrigger().trigger.call(refused), /HTTP 403/);

  const queue = [];
  const { trigger } = await subscribe(t, queue);
  const request = trigger.helpers.httpRequestWithAuthentication;
  trigger.helpers.httpRequestWithAuthentication = async () => { throw new Error('ECONNREFUSED'); };
  mock.timers.tick(5_000);
  await settled();
  assert.match(trigger.logger.log[0], /ECONNREFUSED/);

  trigger.helpers.httpRequestWithAuthentication = request;
  queue.push('j1');
  mock.timers.tick(30_000);
  await settled();
  assert.equal(trigger.executions.length, 1);
});

// Testzweck: Im Editor startet genau ein Auftrag, und der Trigger meldet dafür nichts zurück.
test('manual run takes one job without reporting it', async () => {
  const editor = context(() => ok([{ id: 'j1' }]), { jobType: 'x' }, { getMode: () => 'manual' });
  const { manualTriggerFunction } = await new FlowzerTrigger().trigger.call(editor);
  await manualTriggerFunction();
  assert.equal(editor.requests.length, 1);
  assert.equal(editor.executions[0].done, undefined);
});
