import { defineConfig } from 'vitepress'
import { tql } from './tql'

// GitHub Pages serves the site under /<repo>/; set DOCS_BASE=/ for a root deployment or local preview.
const base = process.env.DOCS_BASE ?? '/telltail/'

export default defineConfig({
  title: 'TellTail',
  description: 'Self-hosted structured logging and tracing server',
  base,
  lang: 'en-US',
  cleanUrls: true,
  lastUpdated: false,
  // Broken internal links fail the build; only links to a local server (examples) are allowed.
  ignoreDeadLinks: 'localhostLinks',
  markdown: { languages: [tql] },
  head: [['link', { rel: 'icon', type: 'image/svg+xml', href: `${base}icon.svg` }]],
  themeConfig: {
    logo: '/icon.svg',
    search: { provider: 'local' },
    nav: [
      { text: 'Guide', link: '/guide/getting-started' },
      { text: 'Query language', link: '/query/reference' },
      { text: 'Configuration', link: '/reference/configuration' },
      { text: 'API', link: '/reference/api' },
    ],
    sidebar: [
      {
        text: 'Getting started',
        items: [
          { text: 'Quick start', link: '/guide/getting-started' },
          { text: 'Install', link: '/guide/install' },
          { text: 'Command-line client', link: '/guide/cli' },
        ],
      },
      {
        text: 'Sending data',
        items: [
          { text: 'Overview and API keys', link: '/ingest/' },
          { text: 'CLEF and JSON over HTTP', link: '/ingest/http' },
          { text: 'OpenTelemetry (OTLP)', link: '/ingest/otlp' },
          { text: 'Browser apps', link: '/ingest/browser' },
          { text: 'Syslog', link: '/ingest/syslog' },
          { text: 'GELF', link: '/ingest/gelf' },
          { text: 'Kafka', link: '/ingest/kafka' },
          { text: 'Object storage (S3)', link: '/ingest/object-storage' },
          { text: 'Log shipping agent', link: '/ingest/agent' },
          { text: 'Logging library setups', link: '/ingest/examples' },
          { text: 'Redaction', link: '/ingest/redaction' },
          { text: 'Parsing pipelines', link: '/ingest/pipelines' },
          { text: 'Enrichment', link: '/ingest/enrichment' },
          { text: 'Ingest filters', link: '/ingest/filters' },
        ],
      },
      {
        text: 'Querying',
        items: [
          { text: 'Searching events', link: '/query/' },
          { text: 'Query language reference', link: '/query/reference' },
        ],
      },
      {
        text: 'Features',
        items: [
          { text: 'Traces', link: '/features/traces' },
          { text: 'Error groups', link: '/features/error-groups' },
          { text: 'Service performance', link: '/features/service-performance' },
          { text: 'Service map', link: '/features/service-map' },
          { text: 'Metrics', link: '/features/metrics' },
          { text: 'Log patterns', link: '/features/log-patterns' },
          { text: 'Profiles', link: '/features/profiles' },
          { text: 'Live tail and signals', link: '/features/live-tail-signals' },
          { text: 'Computed fields', link: '/features/computed-fields' },
          { text: 'Rollups', link: '/features/rollups' },
          { text: 'Dashboards and alerts', link: '/features/dashboards-alerts' },
          { text: 'HTTP checks', link: '/features/http-checks' },
          { text: 'Scheduled reports', link: '/features/reports' },
          { text: 'Pinned events', link: '/features/pinned-events' },
          { text: 'Workspaces', link: '/features/workspaces' },
          { text: 'Plugins', link: '/features/plugins' },
          { text: 'Config as code', link: '/features/templates' },
          { text: 'Assistant', link: '/features/assistant' },
        ],
      },
      {
        text: 'Operations',
        items: [
          { text: 'Retention', link: '/operations/retention' },
          { text: 'Storage usage', link: '/operations/storage-usage' },
          { text: 'Tiered storage', link: '/operations/tiered-storage' },
          { text: 'Event forwarding', link: '/operations/forwarding' },
          { text: 'Backup and restore', link: '/operations/backup' },
          { text: 'Event data snapshots', link: '/operations/snapshots' },
          { text: 'Security', link: '/operations/security' },
          { text: 'Access policies', link: '/operations/access-policies' },
          { text: 'Scaling', link: '/operations/scaling' },
          { text: 'Tenants', link: '/operations/tenants' },
          { text: 'Migration', link: '/operations/migration' },
        ],
      },
      {
        text: 'Reference',
        items: [
          { text: 'Configuration', link: '/reference/configuration' },
          { text: 'HTTP API', link: '/reference/api' },
          { text: 'Writing plugins', link: '/reference/plugin-authoring' },
        ],
      },
    ],
    outline: { level: [2, 3] },
    footer: { message: 'Released under the MIT License.' },
  },
})
