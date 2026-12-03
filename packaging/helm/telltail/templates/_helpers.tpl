{{- define "telltail.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{- define "telltail.fullname" -}}
{{- if .Values.fullnameOverride }}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" }}
{{- else if contains (include "telltail.name" .) .Release.Name }}
{{- .Release.Name | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name (include "telltail.name" .) | trunc 63 | trimSuffix "-" }}
{{- end }}
{{- end }}

{{- define "telltail.labels" -}}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
app.kubernetes.io/part-of: {{ include "telltail.name" . }}
{{- end }}

{{/* Selector labels; pass (dict "ctx" $ "component" "server"). */}}
{{- define "telltail.selectorLabels" -}}
app.kubernetes.io/name: {{ include "telltail.name" .ctx }}
app.kubernetes.io/instance: {{ .ctx.Release.Name }}
app.kubernetes.io/component: {{ .component }}
{{- end }}

{{- define "telltail.scaled" -}}
{{- if eq .Values.mode "scaled" }}true{{ end }}
{{- end }}

{{/* Secret with the external stores' connection strings. Bundled stores' passwords are always in the chart's own Secret. */}}
{{- define "telltail.secretName" -}}
{{- default (include "telltail.fullname" .) .Values.existingSecret }}
{{- end }}

{{/* A bundled store's name; pass (dict "ctx" $ "store" "postgres"). */}}
{{- define "telltail.storeName" -}}
{{- printf "%s-%s" (include "telltail.fullname" .ctx | trunc 52 | trimSuffix "-") .store }}
{{- end }}

{{/*
A bundled store's password: the value, else the one already in the chart's Secret (kept across upgrades), else random.
Pass (dict "ctx" $ "value" <password> "key" <secret key>).
*/}}
{{- define "telltail.password" -}}
{{- if .value }}
{{- .value }}
{{- else }}
{{- $secret := lookup "v1" "Secret" .ctx.Release.Namespace (include "telltail.fullname" .ctx) }}
{{- if and $secret (hasKey $secret.data .key) }}
{{- index $secret.data .key | b64dec }}
{{- else }}
{{- randAlphaNum 32 }}
{{- end }}
{{- end }}
{{- end }}

{{/* Fails unless each scaled-mode store is bundled or has a connection string (in values or existingSecret). */}}
{{- define "telltail.validate" -}}
{{- if include "telltail.scaled" . }}
{{- if and (eq .Values.existingSecret (include "telltail.fullname" .)) (or .Values.clickhouse.bundled.enabled .Values.postgres.bundled.enabled .Values.redis.bundled.enabled) }}
{{- fail "existingSecret must not be named like the release's own Secret when a store is bundled" }}
{{- end }}
{{- range $store := list "clickhouse" "postgres" "redis" }}
{{- $v := index $.Values $store }}
{{- if and (not $v.bundled.enabled) (not $v.connectionString) (not $.Values.existingSecret) }}
{{- fail (printf "mode=scaled needs %s: set %s.connectionString, existingSecret (key %s-connection-string) or %s.bundled.enabled=true" $store $store $store $store) }}
{{- end }}
{{- end }}
{{- else if ne .Values.mode "single" }}
{{- fail "mode must be single or scaled" }}
{{- end }}
{{- end }}
