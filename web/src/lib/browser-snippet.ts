/** The token shown in a snippet when the real one is no longer known (it is shown once, on creation). */
export const tokenPlaceholder = 'tt_...'

/**
 * A ready-to-paste OpenTelemetry web SDK setup that sends a page's traces and logs to `server` with a public key.
 * `token` is the key's token when known (right after creating it), else a placeholder.
 */
export function browserSnippet(server: string, token: string | null, serviceName = 'web-app'): string {
  const base = server.replace(/\/+$/, '')
  return `import { logs } from '@opentelemetry/api-logs'
import { ZoneContextManager } from '@opentelemetry/context-zone'
import { OTLPLogExporter } from '@opentelemetry/exporter-logs-otlp-http'
import { OTLPTraceExporter } from '@opentelemetry/exporter-trace-otlp-http'
import { registerInstrumentations } from '@opentelemetry/instrumentation'
import { DocumentLoadInstrumentation } from '@opentelemetry/instrumentation-document-load'
import { FetchInstrumentation } from '@opentelemetry/instrumentation-fetch'
import { resourceFromAttributes } from '@opentelemetry/resources'
import { BatchLogRecordProcessor, LoggerProvider } from '@opentelemetry/sdk-logs'
import { BatchSpanProcessor, WebTracerProvider } from '@opentelemetry/sdk-trace-web'
import { ATTR_SERVICE_NAME } from '@opentelemetry/semantic-conventions'

const telltail = ${JSON.stringify(base)}
// A public key: safe to ship in the page. It only sends events, from the origins it allows.
const headers = { Authorization: ${JSON.stringify(`Bearer ${token ?? tokenPlaceholder}`)} }
const resource = resourceFromAttributes({ [ATTR_SERVICE_NAME]: ${JSON.stringify(serviceName)} })

const tracerProvider = new WebTracerProvider({
  resource,
  spanProcessors: [new BatchSpanProcessor(new OTLPTraceExporter({ url: \`\${telltail}/v1/traces\`, headers }))],
})
tracerProvider.register({ contextManager: new ZoneContextManager() })

const loggerProvider = new LoggerProvider({
  resource,
  processors: [new BatchLogRecordProcessor(new OTLPLogExporter({ url: \`\${telltail}/v1/logs\`, headers }))],
})
logs.setGlobalLoggerProvider(loggerProvider)

registerInstrumentations({
  instrumentations: [
    new DocumentLoadInstrumentation(),
    new FetchInstrumentation({ ignoreUrls: [/\\/v1\\/(traces|logs)$/] }),
  ],
})
`
}
