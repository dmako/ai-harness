{{- define "h" -}}
H:{{ .x }}
{{- end -}}
{{- define "dollar" }}{{ $.x }}{{ end }}
{{- define "multi" }}
  a: 1
  b: 2
{{ end }}
{{- define "loop" }}{{ if gt (int .n) 0 }}{{ .n }}{{ include "loop" (dict "n" (sub .n 1)) }}{{ end }}{{ end }}
