{{- define "datasynx.fullname" -}}
{{- if contains .Chart.Name .Release.Name -}}{{ .Release.Name | trunc 63 | trimSuffix "-" }}{{- else -}}{{ printf "%s-%s" .Release.Name .Chart.Name | trunc 63 | trimSuffix "-" }}{{- end -}}
{{- end -}}

{{- define "datasynx.labels" -}}
app.kubernetes.io/name: {{ .Chart.Name }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version }}
{{- end -}}

{{- define "datasynx.selector" -}}
app.kubernetes.io/name: {{ .root.Chart.Name }}
app.kubernetes.io/instance: {{ .root.Release.Name }}
app.kubernetes.io/component: {{ .component }}
{{- end -}}

{{- define "datasynx.image" -}}
{{- $v := .root.Values.image -}}
{{- $repo := printf "%s/%s" $v.prefix .component -}}
{{- if $v.registry }}{{ $repo = printf "%s/%s" $v.registry $repo }}{{ end -}}
{{ $repo }}:{{ $v.tag | default .root.Chart.AppVersion }}
{{- end -}}

{{- define "datasynx.secretName" -}}
{{- .Values.existingSecret | default (printf "%s-secrets" (include "datasynx.fullname" .)) -}}
{{- end -}}

{{/* Settings shared by the API and the Workers. */}}
{{- define "datasynx.serverEnv" -}}
- name: Database__ConnectionString
  valueFrom: { secretKeyRef: { name: {{ include "datasynx.secretName" . }}, key: database-connection-string } }
- name: Database__MigrateOnStartup
  value: "true"
- name: ServerKeys__KeyringJson
  valueFrom: { secretKeyRef: { name: {{ include "datasynx.secretName" . }}, key: keyring-json, optional: true } }
- name: App__PublicBaseUrl
  value: https://{{ .Values.hosts.web }}
- name: Email__Smtp__Host
  value: {{ .Values.email.host | quote }}
- name: Email__Smtp__Port
  value: {{ .Values.email.port | quote }}
- name: Email__Smtp__Username
  value: {{ .Values.email.username | quote }}
- name: Email__Smtp__From
  value: {{ .Values.email.from | quote }}
- name: Email__Smtp__Password
  valueFrom: { secretKeyRef: { name: {{ include "datasynx.secretName" . }}, key: smtp-password, optional: true } }
{{- if .Values.customCA.configMap }}
- name: SSL_CERT_FILE
  value: /etc/datasynx/ca/{{ .Values.customCA.key }}
{{- end }}
{{- with .Values.extraEnv }}
{{ toYaml . }}
{{- end }}
{{- end -}}

{{/* The volume mounts of the API and the Workers. */}}
{{- define "datasynx.serverMounts" -}}
- { name: tmp, mountPath: /tmp }
{{- if .Values.customCA.configMap }}
- { name: custom-ca, mountPath: /etc/datasynx/ca, readOnly: true }
{{- end }}
{{- end -}}

{{- define "datasynx.podCommon" -}}
automountServiceAccountToken: false
securityContext: {{- toYaml .Values.podSecurityContext | nindent 2 }}
{{- with .Values.imagePullSecrets }}
imagePullSecrets: {{- toYaml . | nindent 2 }}
{{- end }}
{{- with .Values.nodeSelector }}
nodeSelector: {{- toYaml . | nindent 2 }}
{{- end }}
{{- with .Values.tolerations }}
tolerations: {{- toYaml . | nindent 2 }}
{{- end }}
{{- with .Values.affinity }}
affinity: {{- toYaml . | nindent 2 }}
{{- end }}
{{- with .Values.hostAliases }}
hostAliases: {{- toYaml . | nindent 2 }}
{{- end }}
volumes:
  - name: tmp
    emptyDir: {}
  {{- if .Values.customCA.configMap }}
  - name: custom-ca
    configMap: { name: {{ .Values.customCA.configMap }} }
  {{- end }}
{{- end -}}
