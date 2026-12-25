import { NodeConnectionTypes } from 'n8n-workflow';
import type {
  IDataObject, INodeType, INodeTypeDescription, IRun, ITriggerFunctions, ITriggerResponse,
} from 'n8n-workflow';
import { FlowzerError, postJob, type FlowzerJob } from './api';

const POLL_MS = 5_000;
const POLL_AFTER_ERROR_MS = 30_000;
/** Nach einem Absturz von n8n vergibt Flowzer den Auftrag spätestens nach dieser Zeit neu. */
const LOCK_SECONDS = 300;
const RENEW_MS = 60_000;

async function fetchJobs(context: ITriggerFunctions, maxJobs: number): Promise<FlowzerJob[]> {
  const type = (context.getNodeParameter('jobType') as string).trim();
  const response = await postJob(context, 'fetch', { type, maxJobs, lockSeconds: LOCK_SECONDS });
  return response.result as FlowzerJob[];
}

/** Startet den Workflow für einen Auftrag und hält die Sperre, bis die Ausführung endet. */
async function runJob(context: ITriggerFunctions, job: FlowzerJob): Promise<void> {
  const report = async (path: string, body: IDataObject) => {
    try {
      await postJob(context, `${job.id}/${path}`, body);
    } catch (error) {
      // 404 heißt: Der Workflow hat den Auftrag bereits selbst abgeschlossen.
      if (error instanceof FlowzerError && error.status === 404) return;
      context.logger.warn(`Flowzer job ${job.id}, ${path}: ${(error as Error).message}`);
    }
  };

  const done = context.helpers.createDeferredPromise<IRun>();
  const renewal = setInterval(() => void report('lease', { lockSeconds: LOCK_SECONDS }), RENEW_MS);
  context.emit([[{ json: job }]], undefined, done);
  const failure = await done.promise.then(
    describeEnd,
    (error: Error) => ({ errorMessage: `n8n: ${error.message}` }),
  );
  clearInterval(renewal);
  await report('fail', failure);
}

/** Meldung für den Fall, dass der Workflow den Auftrag nicht selbst abgeschlossen hat. */
function describeEnd({ status, data }: IRun): IDataObject {
  const { error } = data.resultData;
  if (error) return { errorMessage: `n8n: ${error.message}` };
  if (status === 'canceled') return { errorMessage: 'n8n: execution canceled' };
  // Der Workflow hat keine Rückmeldung vorgesehen oder wartet. Ein neuer Versuch hilft nicht,
  // deshalb bleibt der Auftrag als Störung liegen.
  return { errorMessage: `n8n: workflow ended (${status}) without completing the job`, retries: 0 };
}

/** Abonniert einen Auftragstyp und startet je Auftrag eine Ausführung. */
export class FlowzerTrigger implements INodeType {
  description: INodeTypeDescription = {
    displayName: 'Flowzer Trigger',
    name: 'flowzerTrigger',
    icon: 'file:flowzer.svg',
    group: ['trigger'],
    version: 1,
    subtitle: '={{$parameter["jobType"]}}',
    description: 'Starts the workflow when a Flowzer service task is waiting',
    defaults: { name: 'Flowzer Trigger' },
    inputs: [],
    outputs: [NodeConnectionTypes.Main],
    credentials: [{ name: 'flowzerOAuth2Api', required: true }],
    properties: [
      {
        displayName: 'Report the result with the Flowzer node before the workflow ends',
        name: 'notice',
        type: 'notice',
        default: '',
      },
      {
        displayName: 'Job Type',
        name: 'jobType',
        type: 'string',
        default: '',
        required: true,
        description: 'Type of the service task in the Flowzer model',
      },
      {
        displayName: 'Max Parallel Jobs',
        name: 'maxParallelJobs',
        type: 'number',
        default: 5,
        typeOptions: { minValue: 1, maxValue: 100 },
        description: 'Further jobs stay in Flowzer until an execution has ended',
      },
    ],
  };

  async trigger(this: ITriggerFunctions): Promise<ITriggerResponse> {
    let timer: NodeJS.Timeout | undefined;
    let closed = false;
    const closeFunction = async () => {
      closed = true;
      clearTimeout(timer);
    };
    const schedule = (poll: () => Promise<void>, delay: number) => {
      if (!closed) timer = setTimeout(() => void poll(), delay);
    };

    if (this.getMode() === 'manual') {
      // Im Editor laufen oft nur einzelne Nodes. Der Auftrag wird deshalb nicht überwacht: Ohne
      // Rückmeldung läuft nur seine Sperre ab, und er wird ohne verbrauchten Versuch wieder frei.
      const poll = async () => {
        try {
          const [job] = await fetchJobs(this, 1);
          if (job) this.emit([[{ json: job }]]);
          else schedule(poll, POLL_MS);
        } catch (error) {
          this.emitError(error as Error);
        }
      };
      return { closeFunction, manualTriggerFunction: poll };
    }

    const maxParallelJobs = this.getNodeParameter('maxParallelJobs') as number;
    let active = 0;
    const startJobs = async () => {
      if (active >= maxParallelJobs) return;
      for (const job of await fetchJobs(this, maxParallelJobs - active)) {
        active++;
        void runJob(this, job).finally(() => active--);
      }
    };
    const poll = async () => {
      let delay = POLL_MS;
      try {
        await startJobs();
      } catch (error) {
        this.logger.warn(`Flowzer Trigger: ${(error as Error).message}`);
        delay = POLL_AFTER_ERROR_MS;
      }
      schedule(poll, delay);
    };

    // Der erste Abruf darf scheitern: Falsche Zugangsdaten zeigen sich so beim Aktivieren.
    await startJobs();
    schedule(poll, POLL_MS);
    return { closeFunction };
  }
}
