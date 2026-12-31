variable "aws_region" {
  type = string
}

variable "project" {
  type    = string
  default = "strava-sync"
}

variable "site_bucket" {
  description = "Existing portfolio bucket. The worker writes strava.json here."
  type        = string
}

variable "webhook_zip" {
  description = "Path to the built StravaSync.Webhook zip."
  type        = string
}

variable "worker_zip" {
  description = "Path to the built StravaSync.Worker zip."
  type        = string
}

variable "lambda_runtime" {
  type    = string
  default = "dotnet10"
}

variable "strava_athlete_id" {
  type = string
}

variable "strava_verify_token" {
  description = "Shared secret Strava sends back on the webhook handshake."
  type        = string
  sensitive   = true
}

variable "alert_email" {
  description = "Email for DLQ and staleness alarms. Empty means alarms exist but notify nobody."
  type        = string
  default     = ""
}
