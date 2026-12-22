resource "aws_lb" "this" {
  name                       = var.name
  internal                   = true
  load_balancer_type         = "application"
  subnets                    = aws_subnet.private[*].id
  security_groups            = [aws_security_group.this["alb"].id]
  drop_invalid_header_fields = true
  desync_mitigation_mode     = "strictest"
}
resource "aws_route53_zone" "private" {
  name = var.alb_dns_name
  vpc { vpc_id = aws_vpc.this.id }
}
resource "aws_route53_record" "alb" {
  zone_id = aws_route53_zone.private.zone_id
  name    = var.alb_dns_name
  type    = "A"
  alias {
    name                   = aws_lb.this.dns_name
    zone_id                = aws_lb.this.zone_id
    evaluate_target_health = true
  }
}
resource "aws_lb_trust_store" "relay" {
  name                             = "${var.name}-relay"
  ca_certificates_bundle_s3_bucket = var.relay_ca_bucket
  ca_certificates_bundle_s3_key    = var.relay_ca_key
}
locals {
  targets = { ledger = 8081, consolidator = 8082, internal = 8443 }
  public_paths = {
    ledger       = "/v1/merchants/*/entries"
    consolidator = "/v1/merchants/*/daily-balances/*"
  }
}
resource "aws_lb_target_group" "this" {
  for_each             = local.targets
  name                 = "${var.name}-${each.key}"
  target_type          = "ip"
  port                 = each.value
  protocol             = "HTTP"
  vpc_id               = aws_vpc.this.id
  deregistration_delay = 20
  health_check {
    path     = "/readyz"
    port     = each.key == "internal" ? "8082" : "traffic-port"
    matcher  = "200"
    interval = 15
  }
}
resource "aws_lb_listener" "public" {
  load_balancer_arn = aws_lb.this.arn
  port              = 443
  protocol          = "HTTPS"
  ssl_policy        = "ELBSecurityPolicy-TLS13-1-2-2021-06"
  certificate_arn   = var.alb_certificate_arn
  default_action {
    type = "fixed-response"
    fixed_response {
      content_type = "application/json"
      status_code  = "404"
      message_body = "{\"code\":\"NOT_FOUND\"}"
    }
  }
}
resource "aws_lb_listener" "internal" {
  load_balancer_arn = aws_lb.this.arn
  port              = 8443
  protocol          = "HTTPS"
  ssl_policy        = "ELBSecurityPolicy-TLS13-1-2-2021-06"
  certificate_arn   = var.alb_certificate_arn
  mutual_authentication {
    mode                             = "verify"
    trust_store_arn                  = aws_lb_trust_store.relay.arn
    ignore_client_certificate_expiry = false
  }
  default_action {
    type = "fixed-response"
    fixed_response {
      content_type = "application/json"
      status_code  = "404"
      message_body = "{\"code\":\"NOT_FOUND\"}"
    }
  }
}
resource "aws_lb_listener_rule" "public" {
  for_each     = local.public_paths
  listener_arn = aws_lb_listener.public.arn
  priority     = each.key == "ledger" ? 10 : 20
  action {
    type             = "forward"
    target_group_arn = aws_lb_target_group.this[each.key].arn
  }
  condition {
    path_pattern { values = [each.value, "/${local.stage}${each.value}"] }
  }
  condition {
    http_request_method { values = each.key == "ledger" ? ["GET", "POST"] : ["GET"] }
  }
  transform {
    type = "url-rewrite"
    url_rewrite_config {
      rewrite {
        regex   = "^/${local.stage}(/v1/.*)$"
        replace = "$1"
      }
    }
  }
}
resource "aws_lb_listener_rule" "internal" {
  listener_arn = aws_lb_listener.internal.arn
  priority     = 10
  action {
    type             = "forward"
    target_group_arn = aws_lb_target_group.this["internal"].arn
  }
  condition {
    path_pattern { values = ["/internal/v1/entries"] }
  }
  condition {
    http_request_method { values = ["POST"] }
  }
}
resource "aws_apigatewayv2_vpc_link" "this" {
  name               = var.name
  security_group_ids = [aws_security_group.this["link"].id]
  subnet_ids         = aws_subnet.private[*].id
}
resource "aws_api_gateway_rest_api" "this" {
  name = var.name
  endpoint_configuration { types = ["REGIONAL"] }
}
resource "aws_api_gateway_resource" "v1" {
  rest_api_id = aws_api_gateway_rest_api.this.id
  parent_id   = aws_api_gateway_rest_api.this.root_resource_id
  path_part   = "v1"
}
resource "aws_api_gateway_resource" "merchants" {
  rest_api_id = aws_api_gateway_rest_api.this.id
  parent_id   = aws_api_gateway_resource.v1.id
  path_part   = "merchants"
}
resource "aws_api_gateway_resource" "merchant" {
  rest_api_id = aws_api_gateway_rest_api.this.id
  parent_id   = aws_api_gateway_resource.merchants.id
  path_part   = "{merchantId}"
}
resource "aws_api_gateway_resource" "entries" {
  rest_api_id = aws_api_gateway_rest_api.this.id
  parent_id   = aws_api_gateway_resource.merchant.id
  path_part   = "entries"
}
resource "aws_api_gateway_resource" "balances" {
  rest_api_id = aws_api_gateway_rest_api.this.id
  parent_id   = aws_api_gateway_resource.merchant.id
  path_part   = "daily-balances"
}
resource "aws_api_gateway_resource" "date" {
  rest_api_id = aws_api_gateway_rest_api.this.id
  parent_id   = aws_api_gateway_resource.balances.id
  path_part   = "{date}"
}
resource "aws_api_gateway_authorizer" "this" {
  name            = "cognito"
  rest_api_id     = aws_api_gateway_rest_api.this.id
  type            = "COGNITO_USER_POOLS"
  provider_arns   = [aws_cognito_user_pool.this.arn]
  identity_source = "method.request.header.Authorization"
}
locals {
  operations = {
    entry_get = {
      resource_id = aws_api_gateway_resource.entries.id
      method      = "GET"
      path        = "/v1/merchants/{merchantId}/entries"
      scope       = "caixa/entries:read"
      fields      = { "path.merchantId" = true, "querystring.date" = true, "querystring.limit" = false, "querystring.after" = false }
    }
    entry_post = {
      resource_id = aws_api_gateway_resource.entries.id
      method      = "POST"
      path        = "/v1/merchants/{merchantId}/entries"
      scope       = "caixa/entries:write"
      fields      = { "path.merchantId" = true, "header.Idempotency-Key" = true }
    }
    balance_get = {
      resource_id = aws_api_gateway_resource.date.id
      method      = "GET"
      path        = "/v1/merchants/{merchantId}/daily-balances/{date}"
      scope       = "caixa/balances:read"
      fields      = { "path.merchantId" = true, "path.date" = true }
    }
  }
}
resource "aws_api_gateway_method" "this" {
  for_each             = local.operations
  rest_api_id          = aws_api_gateway_rest_api.this.id
  resource_id          = each.value.resource_id
  http_method          = each.value.method
  authorization        = "COGNITO_USER_POOLS"
  authorizer_id        = aws_api_gateway_authorizer.this.id
  authorization_scopes = [each.value.scope]
  request_parameters   = { for field, required in merge(each.value.fields, { "header.Authorization" = true }) : "method.request.${field}" => required }
}
resource "aws_api_gateway_integration" "this" {
  for_each                = local.operations
  rest_api_id             = aws_api_gateway_rest_api.this.id
  resource_id             = each.value.resource_id
  http_method             = aws_api_gateway_method.this[each.key].http_method
  integration_http_method = each.value.method
  type                    = "HTTP_PROXY"
  connection_type         = "VPC_LINK"
  connection_id           = aws_apigatewayv2_vpc_link.this.id
  integration_target      = aws_lb.this.arn
  uri                     = "https://${var.alb_dns_name}:443${each.value.path}"
  request_parameters      = { for field, required in merge(each.value.fields, { "header.Authorization" = true }) : "integration.request.${field}" => "method.request.${field}" }
  depends_on              = [aws_lb_listener_rule.public]
}
resource "aws_api_gateway_deployment" "this" {
  rest_api_id = aws_api_gateway_rest_api.this.id
  triggers = {
    redeployment = sha1(jsonencode([local.operations, var.alb_dns_name, aws_apigatewayv2_vpc_link.this.id, aws_lb.this.arn, aws_api_gateway_authorizer.this.id]))
  }
  lifecycle { create_before_destroy = true }
  depends_on = [aws_api_gateway_integration.this]
}
resource "aws_api_gateway_stage" "this" {
  rest_api_id   = aws_api_gateway_rest_api.this.id
  deployment_id = aws_api_gateway_deployment.this.id
  stage_name    = local.stage
  access_log_settings {
    destination_arn = aws_cloudwatch_log_group.api.arn
    format          = jsonencode({ requestId = "$context.requestId", status = "$context.status", method = "$context.httpMethod", path = "$context.resourcePath", latency = "$context.responseLatency" })
  }
}
resource "aws_api_gateway_method_settings" "this" {
  rest_api_id = aws_api_gateway_rest_api.this.id
  stage_name  = aws_api_gateway_stage.this.stage_name
  method_path = "*/*"
  settings {
    metrics_enabled        = true
    throttling_rate_limit  = 150
    throttling_burst_limit = 300
  }
}
resource "aws_wafv2_web_acl" "this" {
  name  = var.name
  scope = "REGIONAL"
  default_action {
    allow {}
  }
  visibility_config {
    cloudwatch_metrics_enabled = true
    metric_name                = var.name
    sampled_requests_enabled   = false
  }
  rule {
    name     = "common"
    priority = 1
    override_action {
      none {}
    }
    statement {
      managed_rule_group_statement {
        name        = "AWSManagedRulesCommonRuleSet"
        vendor_name = "AWS"
        rule_action_override {
          name = "SizeRestrictions_BODY"
          action_to_use {
            count {}
          }
        }
      }
    }
    visibility_config {
      cloudwatch_metrics_enabled = true
      metric_name                = "common"
      sampled_requests_enabled   = false
    }
  }
  rule {
    name     = "body-limit"
    priority = 0
    action {
      block {}
    }
    statement {
      size_constraint_statement {
        comparison_operator = "GT"
        size                = 16384
        field_to_match {
          body { oversize_handling = "MATCH" }
        }
        text_transformation {
          priority = 0
          type     = "NONE"
        }
      }
    }
    visibility_config {
      cloudwatch_metrics_enabled = true
      metric_name                = "body-limit"
      sampled_requests_enabled   = false
    }
  }
  association_config {
    request_body {
      api_gateway { default_size_inspection_limit = "KB_16" }
    }
  }
}
resource "aws_wafv2_web_acl_association" "this" {
  resource_arn = aws_api_gateway_stage.this.arn
  web_acl_arn  = aws_wafv2_web_acl.this.arn
}
