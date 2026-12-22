terraform {
  required_version = ">= 1.13, < 2.0"
  required_providers {
    aws = {
      source  = "hashicorp/aws"
      version = "= 6.69.0"
    }
  }
}
provider "aws" {
  region = var.region
  default_tags {
    tags = { Project = var.name, Environment = "validation" }
  }
}
variable "region" { default = "us-east-1" }
variable "name" {
  default = "fluxo-caixa"
  validation {
    condition     = can(regex("^[a-z][a-z0-9-]{2,17}$", var.name))
    error_message = "Nome de 3 a 18 caracteres, minúsculo."
  }
}
variable "availability_zones" {
  type    = list(string)
  default = ["us-east-1a", "us-east-1b"]
  validation {
    condition     = length(var.availability_zones) == 2 && length(distinct(var.availability_zones)) == 2
    error_message = "Informe duas zonas distintas na região."
  }
}
variable "alb_dns_name" {
  type        = string
  description = "Nome FQDN coberto por certificado ACM público válido, resolvido na VPC pelo Route53 privado."
}
variable "alb_certificate_arn" {
  type        = string
  description = "ARN de certificado ACM válido na região, para TLS gateway/relay."
}
variable "relay_ca_bucket" { type = string }
variable "relay_ca_key" { type = string }
variable "relay_client_subject" {
  type    = string
  default = "CN=relay"
}
variable "cognito_domain" {
  type        = string
  description = "Prefixo de domínio Cognito único para login de validação."
}
variable "tenant_by_subject" {
  type        = map(string)
  default     = {}
  description = "Mapa administrado de sub Cognito a lojista; não contém segredo."
}
variable "app_image_digest" {
  type        = string
  description = "Digest sha256 da imagem publicada no ECR desta stack."
  default     = "sha256:0000000000000000000000000000000000000000000000000000000000000000"
  validation {
    condition     = can(regex("^sha256:[a-f0-9]{64}$", var.app_image_digest))
    error_message = "Informe digest sha256 da imagem."
  }
}
variable "migration_image_digest" {
  type        = string
  description = "Digest sha256 da imagem de migração publicada no ECR desta stack."
  default     = "sha256:0000000000000000000000000000000000000000000000000000000000000000"
  validation {
    condition     = can(regex("^sha256:[a-f0-9]{64}$", var.migration_image_digest))
    error_message = "Informe digest sha256 da imagem."
  }
}
variable "enable_services" {
  type        = bool
  default     = false
  description = "Habilitar após imagens publicadas, segredos configurados, migrações e mapa de lojistas."
}
variable "db_class" {
  type    = string
  default = "db.t4g.small"
}
variable "replicas" {
  type    = number
  default = 2
  validation {
    condition     = var.replicas >= 2 && floor(var.replicas) == var.replicas
    error_message = "São necessárias pelo menos duas tarefas por serviço."
  }
}
locals {
  stage = "demo"
  modes = {
    ledger       = { domain = "ledger", port = 8081, db_user = "ledger_app" }
    relay        = { domain = "ledger", port = 0, db_user = "relay_app" }
    consolidator = { domain = "consolidation", port = 8082, db_user = "consolidator_app" }
  }
  domains = toset(["ledger", "consolidation"])
}
