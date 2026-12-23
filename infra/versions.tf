terraform {
  required_version = ">= 1.10.0"

  required_providers {
    aws = {
      source  = "hashicorp/aws"
      version = ">= 5.60, < 7.0"
    }
  }

  # Values come from the deploy workflow:
  # bucket, key, region, use_lockfile = true
  backend "s3" {}
}

provider "aws" {
  region = var.aws_region
}
