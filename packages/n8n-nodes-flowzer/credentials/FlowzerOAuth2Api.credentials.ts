import type { ICredentialType, INodeProperties } from 'n8n-workflow';

/**
 * Technischer Worker-Zugang über OAuth2 Client Credentials. Token holen, speichern und nach
 * einem 401 erneuern übernimmt n8n über den Basistyp `oAuth2Api`.
 */
export class FlowzerOAuth2Api implements ICredentialType {
  name = 'flowzerOAuth2Api';
  extends = ['oAuth2Api'];
  displayName = 'Flowzer OAuth2 API';
  documentationUrl =
    'https://github.com/flowzer-io/flowzer-bpmn-core-engine/tree/main/packages/n8n-nodes-flowzer';
  properties: INodeProperties[] = [
    {
      displayName: 'Flowzer URL',
      name: 'baseUrl',
      type: 'string',
      default: '',
      required: true,
      placeholder: 'https://flowzer.example.com',
    },
    { displayName: 'Grant Type', name: 'grantType', type: 'hidden', default: 'clientCredentials' },
    {
      displayName: 'Access Token URL',
      name: 'accessTokenUrl',
      type: 'string',
      default: '',
      required: true,
      placeholder: 'https://login.example.com/realms/flowzer/protocol/openid-connect/token',
    },
  ];
}
