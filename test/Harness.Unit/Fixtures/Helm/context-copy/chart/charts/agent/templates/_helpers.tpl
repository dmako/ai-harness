{{/* Memory as Kubernetes writes it, in bytes. */}}
{{- define "agent.bytes" }}
  {{- $memory := lower . -}}
  {{- if hasSuffix "ti" $memory -}}
    {{- $memory = mulf (trimSuffix "ti" $memory | float64) 0x1p40 -}}
  {{- else if hasSuffix "gi" $memory -}}
    {{- $memory = mulf (trimSuffix "gi" $memory | float64) 0x1p30 -}}
  {{- else if hasSuffix "mi" $memory -}}
    {{- $memory = mulf (trimSuffix "mi" $memory | float64) 0x1p20 -}}
  {{- end }}
  {{- $memory }}
{{- end }}

{{- define "agent.memlimit" }}
{{- printf "%dMiB" (divf (include "agent.bytes" . | mulf 0.8) 0x1p20 | floor | int64) -}}
{{- end }}

{{- define "agent.base" -}}
{{- if .Values.extra }}
{{- $_ := set .Values.config "extensions" (dict "health" (dict "port" 13133)) }}
{{- end }}
{{- .Values.config | toYaml }}
{{- end }}

{{/* The configuration is made with a copy of the whole context, so that the values stay as they are. */}}
{{- define "agent.config" -}}
{{- $values := deepCopy .Values }}
{{- $_ := set $values "mode" "copied" }}
{{- $data := dict "Values" $values | mustMergeOverwrite (deepCopy .) }}
{{- $config := include "agent.base" $data | fromYaml }}
{{- $_ := set $config "about" (dict
  "chart" $data.Chart.Name
  "root" $data.Chart.IsRoot
  "mode" $data.Values.mode
  "release" $data.Release.Name
  "template" $data.Template.Name
  "motd" ($data.Files.Get "files/motd" | trim)
  "kubernetes" $data.Capabilities.KubeVersion.Version
  "policy" ($data.Capabilities.APIVersions.Has "policy/v1")) }}
{{- tpl (toYaml $config) . }}
{{- end }}
