{{/* names and labels */}}
{{- define "constructs.name" -}}
{{- printf "%s-%s" .Release.Name (.Values.nameOverride | default .Chart.Name) | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "$.odd/labels" }}
app.kubernetes.io/name: {{ include "constructs.name" . }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
{{- end }}

{{- define "constructs.app" -}}
{{- $ctx := . -}}
{{- $app := mergeOverwrite (deepCopy $ctx.root.Values.defaults) $ctx.app -}}
name: {{ $ctx.name }}
port: {{ $app.port }}
memory: {{ $app.limits.memory }}
{{- with $app.limits.cpu }}
cpu: {{ . }}
{{- end }}
first: {{ $.name }}
{{- end -}}
