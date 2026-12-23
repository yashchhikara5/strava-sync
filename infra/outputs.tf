output "webhook_url" {
  value = aws_lambda_function_url.webhook.function_url
}

output "webhook_function_name" {
  value = aws_lambda_function.webhook.function_name
}

output "worker_function_name" {
  value = aws_lambda_function.worker.function_name
}

output "queue_url" {
  value = aws_sqs_queue.events.url
}

output "dlq_url" {
  value = aws_sqs_queue.dlq.url
}

output "table_name" {
  value = aws_dynamodb_table.activities.name
}
