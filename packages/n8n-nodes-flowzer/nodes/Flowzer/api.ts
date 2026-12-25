import type { IDataObject, IExecuteFunctions, ITriggerFunctions } from 'n8n-workflow';

type Context = IExecuteFunctions | ITriggerFunctions;

/** Ein Auftrag, wie `POST /job/fetch` ihn liefert; hier stehen nur die benutzten Felder. */
export interface FlowzerJob extends IDataObject {
  id: string;
  variables: IDataObject;
}

/** Antwort von Flowzer mit einem Fehlerstatus. */
export class FlowzerError extends Error {
  constructor(message: string, readonly status: number) {
    super(message);
  }
}

/**
 * Sendet eine Worker-Anfrage. Flowzer vergibt einen Auftrag an Anmeldung und Worker-Kennung
 * zusammen. Trigger und Flowzer-Node desselben Workflows bilden hier dieselbe Kennung, deshalb
 * muss niemand sie durch den Workflow reichen.
 */
export async function postJob(context: Context, path: string, body: IDataObject): Promise<IDataObject> {
  const { baseUrl } = await context.getCredentials('flowzerOAuth2Api');
  const request = context.helpers.httpRequestWithAuthentication.call(context, 'flowzerOAuth2Api', {
    method: 'POST',
    url: `${String(baseUrl).trim().replace(/\/+$/, '')}/job/${path}`,
    body: { workerId: `n8n:${context.getWorkflow().id}`, ...body },
    json: true,
    timeout: 30_000,
    disableFollowRedirect: true,
    returnFullResponse: true,
    // Ein 401 muss als Fehler ankommen, sonst erneuert n8n das abgelaufene Token nicht.
    ignoreHttpStatusErrors: { ignore: true, except: [401] },
  });
  const { statusCode, body: result } = await request.catch((error: Error) => {
    // Nur die Meldung weitergeben: Das Fehlerobjekt enthält die Anfrage samt Token.
    throw new Error(`Flowzer request failed: ${error.message}`);
  }) as { statusCode: number; body?: IDataObject };

  if (statusCode !== 200 || result?.successful !== true) {
    const reason = result?.errorMessage ?? result?.detail ?? 'unexpected response, check the Flowzer URL';
    throw new FlowzerError(`Flowzer (HTTP ${statusCode}): ${reason}`, statusCode);
  }
  return result;
}
