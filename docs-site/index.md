---
layout: home

hero:
  name: TellTail
  text: Structured logs and traces, self-hosted
  tagline: One process, one data folder. Send logs over HTTP or OpenTelemetry, search them with a small query language, and get alerted when something breaks.
  image:
    src: /icon.svg
    alt: TellTail
  actions:
    - theme: brand
      text: Quick start
      link: /guide/getting-started
    - theme: alt
      text: Query language
      link: /query/reference

features:
  - title: Send anything
    details: CLEF and JSON over HTTP, OpenTelemetry logs and traces over HTTP or gRPC. API keys with per-key minimum level, applied properties and redaction.
    link: /ingest/
  - title: Query
    details: TQL filters with typed comparisons, text search and nested properties; aggregates with group by and time buckets.
    link: /query/reference
  - title: Watch
    details: Live tail, saved signals, dashboards of aggregate panels, HTTP health checks and alerts to email, Slack, Teams, a signed webhook, PagerDuty, Opsgenie, or GitHub and Jira issues.
    link: /features/dashboards-alerts
  - title: Run it your way
    details: Docker, a Linux or Windows service package, or several nodes on ClickHouse, PostgreSQL and Redis (Compose or Helm).
    link: /guide/install
---
