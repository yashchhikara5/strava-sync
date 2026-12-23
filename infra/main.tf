data "aws_caller_identity" "current" {}

locals {
  account_id = data.aws_caller_identity.current.account_id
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

resource "aws_ssm_parameter" "client_id" {
  name  = "/strava-sync/client-id"
  type  = "SecureString"
  value = var.strava_client_id
}

resource "aws_ssm_parameter" "client_secret" {
  name  = "/strava-sync/client-secret"
  type  = "SecureString"
  value = var.strava_client_secret
}

# Strava rotates the refresh token on every refresh. The worker writes the new
# value back, so Terraform must not overwrite it on later applies.
resource "aws_ssm_parameter" "refresh_token" {
  name  = "/strava-sync/refresh-token"
  type  = "SecureString"
  value = var.strava_refresh_token

  lifecycle {
    ignore_changes = [value]
  }
}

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
    actions   = ["dynamodb:PutItem", "dynamodb:DeleteItem", "dynamodb:Query"]
    resources = [aws_dynamodb_table.activities.arn]
  }

  statement {
    actions   = ["s3:PutObject"]
    resources = ["arn:aws:s3:::${var.site_bucket}/strava.json"]
  }

  statement {
    actions = ["ssm:GetParameter", "ssm:GetParameters"]
    resources = [
      "arn:aws:ssm:${var.aws_region}:${local.account_id}:parameter/strava-sync/client-id",
      "arn:aws:ssm:${var.aws_region}:${local.account_id}:parameter/strava-sync/client-secret",
      "arn:aws:ssm:${var.aws_region}:${local.account_id}:parameter/strava-sync/refresh-token",
    ]
  }

  statement {
    actions   = ["ssm:PutParameter"]
    resources = ["arn:aws:ssm:${var.aws_region}:${local.account_id}:parameter/strava-sync/refresh-token"]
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
  memory_size      = 256

  environment {
    variables = {
      QUEUE_URL            = aws_sqs_queue.events.url
      STRAVA_ATHLETE_ID    = var.strava_athlete_id
      STRAVA_VERIFY_TOKEN  = var.strava_verify_token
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
  memory_size      = 256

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
