import { NodeConnectionTypes, NodeOperationError } from 'n8n-workflow';
import type { IDataObject, IExecuteFunctions, INodeExecutionData, INodeType, INodeTypeDescription } from 'n8n-workflow';
import { postJob, type FlowzerJob } from './api';

/** Meldet das Ergebnis eines Auftrags, den der Flowzer Trigger geholt hat. */
export class Flowzer implements INodeType {
  description: INodeTypeDescription = {
    displayName: 'Flowzer',
    name: 'flowzer',
    icon: 'file:flowzer.svg',
    group: ['output'],
    version: 1,
    subtitle: '={{$parameter["operation"] === "complete" ? "Complete Job" : "Throw BPMN Error"}}',
    description: 'Reports the result of a Flowzer service task',
    defaults: { name: 'Flowzer' },
    inputs: [NodeConnectionTypes.Main],
    outputs: [NodeConnectionTypes.Main],
    credentials: [{ name: 'flowzerOAuth2Api', required: true }],
    properties: [
      {
        displayName: 'Operation',
        name: 'operation',
        type: 'options',
        noDataExpression: true,
        default: 'complete',
        options: [
          {
            name: 'Complete Job',
            value: 'complete',
            action: 'Complete a job',
            description: 'Continue the process with the result',
          },
          {
            name: 'Throw BPMN Error',
            value: 'throw-error',
            action: 'Throw a BPMN error',
            description: 'Continue on the error path of the model',
          },
        ],
      },
      {
        displayName: 'Job',
        name: 'job',
        type: 'json',
        required: true,
        default: "={{ $('Flowzer Trigger').first().json }}",
        description: 'The job as delivered by the Flowzer Trigger',
      },
      {
        displayName: 'Error Code',
        name: 'errorCode',
        type: 'string',
        required: true,
        default: '',
        displayOptions: { show: { operation: ['throw-error'] } },
        description: 'Code of the error event in the model',
      },
      {
        displayName: 'Error Message',
        name: 'errorMessage',
        type: 'string',
        default: '',
        displayOptions: { show: { operation: ['throw-error'] } },
      },
      {
        displayName: 'Variables',
        name: 'variables',
        type: 'json',
        default: '={{ $json }}',
        description: 'JSON object with the values for the process. By default all fields of the input item.',
      },
    ],
  };

  async execute(this: IExecuteFunctions): Promise<INodeExecutionData[][]> {
    const items = this.getInputData();
    // Ein Auftrag lässt sich nur einmal abschließen; das zweite Element ginge verloren.
    if (items.length !== 1) {
      throw new NodeOperationError(this.getNode(), 'A job has exactly one result. Combine the items first, for example with Aggregate.');
    }

    const operation = this.getNodeParameter('operation', 0) as string;
    const job = this.getNodeParameter('job', 0, undefined, { ensureType: 'json' }) as FlowzerJob;
    const variables = this.getNodeParameter('variables', 0, undefined, { ensureType: 'json' }) as IDataObject;
    const body: IDataObject = { workerId: job.lockedBy, variables };
    if (operation === 'throw-error') {
      body.errorCode = this.getNodeParameter('errorCode', 0) as string;
      body.errorMessage = this.getNodeParameter('errorMessage', 0) as string;
    }

    try {
      await postJob(this, `${encodeURIComponent(job.id)}/${operation}`, body);
    } catch (error) {
      throw new NodeOperationError(this.getNode(), error as Error);
    }
    return [items];
  }
}
