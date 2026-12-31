data "aws_caller_identity" "current" {}

locals {
  account_id            = data.aws_caller_identity.current.account_id
  webhook_function_name = "${var.project}-webhook"
  worker_function_name  = "${var.project}-worker"
}

# ---------------------------------------------------------------------------
# Storage
# ---------------------------------------------------------------------------

resource "aws_dynamodb_table" "activities" {
  name         = "${var.project}-activities"
  billing_mode = "PAY_PER_REQUEST"
  hash_key     = "pk"
  range_key    = "sk"

  attribute {
    name = "pk"
    type = "S"
  }

  attribute {
    name = "sk"
    type = "S"
  }

  server_side_encryption {
    enabled = true
  }
}

# ---------------------------------------------------------------------------
# Queue and dead-letter queue
# ---------------------------------------------------------------------------

resource "aws_sqs_queue" "dlq" {
  name                      = "${var.project}-dlq"
  message_retention_seconds = 1209600
}

resource "aws_sqs_queue" "events" {
  name                       = "${var.project}-events"
  visibility_timeout_seconds = 90
  redrive_policy = jsonencode({
    deadLetterTargetArn = aws_sqs_queue.dlq.arn
    maxReceiveCount     = 3
  })
}

# ---------------------------------------------------------------------------
# Secrets in SSM Parameter Store
# ---------------------------------------------------------------------------
# /strava-sync/client-id, /strava-sync/client-secret and
# /strava-sync/refresh-token are created once, outside Terraform (see
# README). The worker reads them at cold start, writes the rotated
# refresh token back, and creates /strava-sync/access-token plus
# /strava-sync/access-token-expires-at on first refresh so cold starts
# can reuse a still-valid access token. Terraform deliberately does not read them: the
# values would otherwise sit in state and flow through CI for nothing.

# ---------------------------------------------------------------------------
# IAM
# ---------------------------------------------------------------------------

data "aws_iam_policy_document" "lambda_assume" {
  statement {
    actions = ["sts:AssumeRole"]

    principals {
      type        = "Service"
      identifiers = ["lambda.amazonaws.com"]
    }
  }
}

resource "aws_iam_role" "webhook" {
  name               = "${var.project}-webhook-role"
  assume_role_policy = data.aws_iam_policy_document.lambda_assume.json
}

resource "aws_iam_role_policy_attachment" "webhook_basic" {
  role       = aws_iam_role.webhook.name
  policy_arn = "arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole"
}

data "aws_iam_policy_document" "webhook" {
  statement {
    actions   = ["sqs:SendMessage"]
    resources = [aws_sqs_queue.events.arn]
  }
}

resource "aws_iam_role_policy" "webhook" {
  name   = "${var.project}-webhook-sqs"
  role   = aws_iam_role.webhook.id
  policy = data.aws_iam_policy_document.webhook.json
}

resource "aws_iam_role" "worker" {
  name               = "${var.project}-worker-role"
  assume_role_policy = data.aws_iam_policy_document.lambda_assume.json
}

resource "aws_iam_role_policy_attachment" "worker_basic" {
  role       = aws_iam_role.worker.name
  policy_arn = "arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole"
}

data "aws_iam_policy_document" "worker" {
  statement {
    actions   = ["dynamodb:PutItem", "dynamodb:GetItem", "dynamodb:Query", "dynamodb:DeleteItem"]
    resources = [aws_dynamodb_table.activities.arn]
  }

  statement {
    actions   = ["s3:PutObject", "s3:GetObject"]
    resources = ["arn:aws:s3:::${var.site_bucket}/strava.json"]
  }

  statement {
    actions = ["ssm:GetParameter", "ssm:GetParameters"]
    resources = [
      "arn:aws:ssm:${var.aws_region}:${local.account_id}:parameter/strava-sync/client-id",
      "arn:aws:ssm:${var.aws_region}:${local.account_id}:parameter/strava-sync/client-secret",
      "arn:aws:ssm:${var.aws_region}:${local.account_id}:parameter/strava-sync/refresh-token",
      "arn:aws:ssm:${var.aws_region}:${local.account_id}:parameter/strava-sync/access-token",
      "arn:aws:ssm:${var.aws_region}:${local.account_id}:parameter/strava-sync/access-token-expires-at",
    ]
  }

  statement {
    actions = ["ssm:PutParameter"]
    resources = [
      "arn:aws:ssm:${var.aws_region}:${local.account_id}:parameter/strava-sync/refresh-token",
      "arn:aws:ssm:${var.aws_region}:${local.account_id}:parameter/strava-sync/access-token",
      "arn:aws:ssm:${var.aws_region}:${local.account_id}:parameter/strava-sync/access-token-expires-at",
    ]
  }

  statement {
    actions   = ["sqs:ReceiveMessage", "sqs:DeleteMessage", "sqs:GetQueueAttributes", "sqs:GetQueueUrl"]
    resources = [aws_sqs_queue.events.arn]
  }
}

resource "aws_iam_role_policy" "worker" {
  name   = "${var.project}-worker-access"
  role   = aws_iam_role.worker.id
  policy = data.aws_iam_policy_document.worker.json
}

# ---------------------------------------------------------------------------
# Log groups
# ---------------------------------------------------------------------------

resource "aws_cloudwatch_log_group" "webhook" {
  name              = "/aws/lambda/${local.webhook_function_name}"
  retention_in_days = 14
}

resource "aws_cloudwatch_log_group" "worker" {
  name              = "/aws/lambda/${local.worker_function_name}"
  retention_in_days = 14
}

# ---------------------------------------------------------------------------
# Webhook Lambda (public Function URL)
# ---------------------------------------------------------------------------

resource "aws_lambda_function" "webhook" {
  function_name    = local.webhook_function_name
  role             = aws_iam_role.webhook.arn
  runtime          = var.lambda_runtime
  handler          = "StravaSync.Webhook::StravaSync.Webhook.Function::FunctionHandler"
  filename         = var.webhook_zip
  source_code_hash = filebase64sha256(var.webhook_zip)
  timeout          = 10
  # 512 MB buys proportionally more CPU, which is what .NET cold start
  # waits on; at this volume it is still effectively free.
  memory_size = 512

  environment {
    variables = {
      QUEUE_URL           = aws_sqs_queue.events.url
      STRAVA_ATHLETE_ID   = var.strava_athlete_id
      STRAVA_VERIFY_TOKEN = var.strava_verify_token
    }
  }

  depends_on = [
    aws_cloudwatch_log_group.webhook,
    aws_iam_role_policy.webhook,
  ]
}

resource "aws_lambda_function_url" "webhook" {
  function_name      = aws_lambda_function.webhook.function_name
  authorization_type = "NONE"
}

resource "aws_lambda_permission" "webhook_url" {
  statement_id           = "AllowPublicFunctionUrl"
  action                 = "lambda:InvokeFunctionUrl"
  function_name          = aws_lambda_function.webhook.function_name
  principal              = "*"
  function_url_auth_type = "NONE"
}

# ---------------------------------------------------------------------------
# Worker Lambda (SQS trigger)
# ---------------------------------------------------------------------------

resource "aws_lambda_function" "worker" {
  function_name    = local.worker_function_name
  role             = aws_iam_role.worker.arn
  runtime          = var.lambda_runtime
  handler          = "StravaSync.Worker::StravaSync.Worker.Function::FunctionHandler"
  filename         = var.worker_zip
  source_code_hash = filebase64sha256(var.worker_zip)
  timeout          = 60
  memory_size      = 512
  # No reserved concurrency: the account's Lambda concurrency limit is
  # too low to reserve any (apply fails below the unreserved minimum).
  # Concurrent containers are safe anyway: applies are event-time
  # stamped and idempotent, publishes are last-writer-wins on the same
  # derived payload, and token refresh runs under a DynamoDB lock with
  # the access token persisted in SSM (see TokenStore.cs).

  environment {
    variables = {
      TABLE_NAME  = aws_dynamodb_table.activities.name
      SITE_BUCKET = var.site_bucket
    }
  }

  depends_on = [
    aws_cloudwatch_log_group.worker,
    aws_iam_role_policy.worker,
  ]
}

resource "aws_lambda_event_source_mapping" "worker_sqs" {
  event_source_arn        = aws_sqs_queue.events.arn
  function_name           = aws_lambda_function.worker.arn
  batch_size              = 10
  function_response_types = ["ReportBatchItemFailures"]
}

# ---------------------------------------------------------------------------
# Scheduled reconcile (self-healing for missed webhooks). Every 6 days,
# not 7: the staleness alarm below needs a day of slack inside its
# 7-day CloudWatch evaluation cap (see publish_stale). Resource names
# keep "weekly" so Terraform updates the rule in place, not recreate it.
# ---------------------------------------------------------------------------

resource "aws_cloudwatch_event_rule" "weekly_reconcile" {
  name                = "${var.project}-weekly-reconcile"
  description         = "Reconcile all activities from Strava and republish strava.json"
  schedule_expression = "rate(6 days)"
}

resource "aws_cloudwatch_event_target" "weekly_reconcile" {
  rule      = aws_cloudwatch_event_rule.weekly_reconcile.name
  target_id = "worker"
  arn       = aws_lambda_function.worker.arn
  input     = "{}"
}

resource "aws_lambda_permission" "weekly_reconcile" {
  statement_id  = "AllowWeeklyReconcile"
  action        = "lambda:InvokeFunction"
  function_name = aws_lambda_function.worker.function_name
  principal     = "events.amazonaws.com"
  source_arn    = aws_cloudwatch_event_rule.weekly_reconcile.arn
}

# ---------------------------------------------------------------------------
# Alarms: DLQ depth and publish heartbeat
# ---------------------------------------------------------------------------

resource "aws_sns_topic" "alerts" {
  name = "${var.project}-alerts"
}

# Email subscriptions need a one-time confirmation click in the inbox.
# With alert_email empty the alarms still exist and show in the console,
# they just notify nobody.
resource "aws_sns_topic_subscription" "alerts_email" {
  count     = var.alert_email == "" ? 0 : 1
  topic_arn = aws_sns_topic.alerts.arn
  protocol  = "email"
  endpoint  = var.alert_email
}

resource "aws_cloudwatch_metric_alarm" "dlq_not_empty" {
  alarm_name          = "${var.project}-dlq-not-empty"
  alarm_description   = "A Strava event failed 3 receives and landed in the DLQ. Inspect and redrive it."
  namespace           = "AWS/SQS"
  metric_name         = "ApproximateNumberOfMessagesVisible"
  dimensions          = { QueueName = aws_sqs_queue.dlq.name }
  statistic           = "Maximum"
  period              = 60
  evaluation_periods  = 1
  threshold           = 1
  comparison_operator = "GreaterThanOrEqualToThreshold"
  treat_missing_data  = "notBreaching"
  alarm_actions       = [aws_sns_topic.alerts.arn]
  ok_actions          = [aws_sns_topic.alerts.arn]
}

# The worker logs STRAVA_SYNC_HEARTBEAT after every successful publish or
# reconcile. CloudWatch caps alarm evaluation at one week
# (evaluation_periods * period <= 604800 for period >= 3600), so the
# original 8 x 1-day alarm was rejected by PutMetricAlarm. 7 x 1-day is
# the longest window allowed; the reconcile runs every 6 days so a
# healthy pipeline always heartbeats inside that window, and seven
# consecutive silent days means broken, not quiet. Tradeoff vs the
# original design: detection is ~7 days after the last heartbeat
# instead of 8, paid for with one extra reconcile a month.
resource "aws_cloudwatch_log_metric_filter" "heartbeat" {
  name           = "${var.project}-heartbeat"
  log_group_name = aws_cloudwatch_log_group.worker.name
  pattern        = "STRAVA_SYNC_HEARTBEAT"

  metric_transformation {
    name          = "PublishHeartbeat"
    namespace     = "StravaSync"
    value         = "1"
    default_value = "0"
  }
}

resource "aws_cloudwatch_metric_alarm" "publish_stale" {
  alarm_name          = "${var.project}-publish-stale"
  alarm_description   = "No successful strava.json publish or reconcile for 7 days."
  namespace           = "StravaSync"
  metric_name         = "PublishHeartbeat"
  statistic           = "Sum"
  period              = 86400
  evaluation_periods  = 7
  datapoints_to_alarm = 7
  threshold           = 1
  comparison_operator = "LessThanThreshold"
  treat_missing_data  = "breaching"
  alarm_actions       = [aws_sns_topic.alerts.arn]
  ok_actions          = [aws_sns_topic.alerts.arn]
}
