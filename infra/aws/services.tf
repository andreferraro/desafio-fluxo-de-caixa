resource "aws_ecs_cluster" "this" { name = var.name }
locals {
  migration_modes = { for name in local.domains : "migration-${name}" => name }
  secret_arns = merge(
    { for mode, config in local.modes : mode => concat([aws_secretsmanager_secret.app_db[mode].arn], mode == "relay" ? [aws_secretsmanager_secret.relay_cert.arn] : []) },
    { for mode, domain in local.migration_modes : mode => concat(
      [aws_db_instance.this[domain].master_user_secret[0].secret_arn],
      [for name, config in local.modes : aws_secretsmanager_secret.app_db[name].arn if config.domain == domain]
    ) }
  )
}
resource "aws_iam_role" "execution" {
  for_each = local.secret_arns
  name     = "${var.name}-${each.key}-exec"
  assume_role_policy = jsonencode({
    Version   = "2012-10-17"
    Statement = [{ Effect = "Allow", Principal = { Service = "ecs-tasks.amazonaws.com" }, Action = "sts:AssumeRole" }]
  })
}
resource "aws_iam_role_policy_attachment" "ecs_execution" {
  for_each   = aws_iam_role.execution
  role       = each.value.name
  policy_arn = "arn:aws:iam::aws:policy/service-role/AmazonECSTaskExecutionRolePolicy"
}
resource "aws_iam_role_policy" "secrets" {
  for_each = local.secret_arns
  role     = aws_iam_role.execution[each.key].id
  policy = jsonencode({
    Version   = "2012-10-17"
    Statement = [{ Effect = "Allow", Action = "secretsmanager:GetSecretValue", Resource = each.value }]
  })
}
resource "aws_ecs_task_definition" "app" {
  for_each                 = local.modes
  family                   = "${var.name}-${each.key}"
  requires_compatibilities = ["FARGATE"]
  network_mode             = "awsvpc"
  cpu                      = 512
  memory                   = 1024
  execution_role_arn       = aws_iam_role.execution[each.key].arn
  runtime_platform {
    operating_system_family = "LINUX"
    cpu_architecture        = "X86_64"
  }
  container_definitions = jsonencode([{
    name                   = each.key
    image                  = "${aws_ecr_repository.images["app"].repository_url}@${var.app_image_digest}"
    command                = [each.key]
    essential              = true
    readonlyRootFilesystem = true
    portMappings = each.key == "consolidator" ? [
      { containerPort = 8082, protocol = "tcp" }, { containerPort = 8443, protocol = "tcp" }
    ] : each.value.port > 0 ? [{ containerPort = each.value.port, protocol = "tcp" }] : []
    environment = concat([
      { name = "SECURITY_MODE", value = "aws" },
      { name = "HOST", value = "0.0.0.0" },
      { name = "LOG_LEVEL", value = "Information" },
      { name = "DATABASE_URL", value = "Host=${aws_db_instance.this[each.value.domain].address};Database=${each.value.domain};Username=${each.value.db_user};SSL Mode=VerifyFull;Root Certificate=/etc/ssl/certs/rds-global-bundle.pem" }
      ], each.key == "relay" ? [
      { name = "CONSOLIDATOR_URL", value = "https://${var.alb_dns_name}:8443" }
      ] : [
      { name = "PORT", value = tostring(each.value.port) },
      { name = "JWT_AUTHORITY", value = "https://${aws_cognito_user_pool.this.endpoint}" },
      { name = "JWT_AUDIENCE", value = aws_cognito_user_pool_client.this.id },
      { name = "JWT_SCOPE_PREFIX", value = "caixa/" },
      { name = "JWT_SUBJECT_MERCHANTS", value = jsonencode(var.tenant_by_subject) }
      ], each.key == "consolidator" ? [
      { name = "INTERNAL_PORT", value = "8443" },
      { name = "MTLS_CLIENT_SUBJECT", value = var.relay_client_subject }
    ] : [])
    secrets = concat([
      { name = "DATABASE_PASSWORD", valueFrom = aws_secretsmanager_secret.app_db[each.key].arn }
      ], each.key == "relay" ? [
      { name = "CLIENT_CERT_PFX_B64", valueFrom = "${aws_secretsmanager_secret.relay_cert.arn}:pfx::" },
      { name = "CLIENT_CERT_PASSWORD", valueFrom = "${aws_secretsmanager_secret.relay_cert.arn}:password::" }
    ] : [])
    logConfiguration = {
      logDriver = "awslogs"
      options   = { awslogs-group = aws_cloudwatch_log_group.ecs.name, awslogs-region = var.region, awslogs-stream-prefix = each.key }
    }
  }])
}
resource "aws_ecs_task_definition" "migration" {
  for_each                 = local.migration_modes
  family                   = "${var.name}-${each.key}"
  requires_compatibilities = ["FARGATE"]
  network_mode             = "awsvpc"
  cpu                      = 256
  memory                   = 512
  execution_role_arn       = aws_iam_role.execution[each.key].arn
  runtime_platform {
    operating_system_family = "LINUX"
    cpu_architecture        = "X86_64"
  }
  container_definitions = jsonencode([{
    name      = "migration"
    image     = "${aws_ecr_repository.images["migration"].repository_url}@${var.migration_image_digest}"
    command   = [each.value]
    essential = true
    environment = [
      { name = "PGHOST", value = aws_db_instance.this[each.value].address },
      { name = "PGDATABASE", value = each.value },
      { name = "PGUSER", value = "bootstrap_admin" },
      { name = "PGSSLMODE", value = "verify-full" },
      { name = "PGSSLROOTCERT", value = "/etc/ssl/certs/rds-global-bundle.pem" }
    ]
    secrets = concat([
      { name = "PGPASSWORD", valueFrom = "${aws_db_instance.this[each.value].master_user_secret[0].secret_arn}:password::" }
      ], each.value == "ledger" ? [
      { name = "LEDGER_PASSWORD", valueFrom = aws_secretsmanager_secret.app_db["ledger"].arn },
      { name = "RELAY_PASSWORD", valueFrom = aws_secretsmanager_secret.app_db["relay"].arn }
      ] : [
      { name = "CONSOLIDATOR_PASSWORD", valueFrom = aws_secretsmanager_secret.app_db["consolidator"].arn }
    ])
    logConfiguration = {
      logDriver = "awslogs"
      options   = { awslogs-group = aws_cloudwatch_log_group.ecs.name, awslogs-region = var.region, awslogs-stream-prefix = each.key }
    }
  }])
}
resource "aws_ecs_service" "app" {
  for_each                           = local.modes
  name                               = each.key
  cluster                            = aws_ecs_cluster.this.id
  task_definition                    = aws_ecs_task_definition.app[each.key].arn
  launch_type                        = "FARGATE"
  platform_version                   = "1.4.0"
  desired_count                      = var.enable_services ? var.replicas : 0
  deployment_minimum_healthy_percent = 100
  deployment_maximum_percent         = 200
  wait_for_steady_state              = true
  availability_zone_rebalancing      = "ENABLED"
  health_check_grace_period_seconds  = each.key == "relay" ? null : 30
  deployment_circuit_breaker {
    enable   = true
    rollback = true
  }
  network_configuration {
    subnets          = aws_subnet.private[*].id
    security_groups  = [aws_security_group.this[each.key].id]
    assign_public_ip = false
  }
  dynamic "load_balancer" {
    for_each = each.key == "ledger" ? ["ledger"] : each.key == "consolidator" ? ["consolidator", "internal"] : []
    content {
      target_group_arn = aws_lb_target_group.this[load_balancer.value].arn
      container_name   = each.key
      container_port   = local.targets[load_balancer.value]
    }
  }
  lifecycle {
    precondition {
      condition     = !var.enable_services || (var.app_image_digest != "sha256:0000000000000000000000000000000000000000000000000000000000000000" && length(var.tenant_by_subject) > 0)
      error_message = "Publique a imagem, execute as migrações e configure o mapa sub/lojista antes de habilitar os serviços."
    }
  }
  depends_on = [
    aws_lb_listener_rule.public, aws_lb_listener_rule.internal,
    aws_iam_role_policy_attachment.ecs_execution, aws_iam_role_policy.secrets,
    aws_route_table_association.private, aws_route53_record.alb
  ]
}
output "api_url" { value = aws_api_gateway_stage.this.invoke_url }
output "cluster" { value = aws_ecs_cluster.this.name }
output "region" { value = var.region }
output "ecr" { value = { for k, v in aws_ecr_repository.images : k => v.repository_url } }
output "cognito" {
  value = {
    user_pool_id = aws_cognito_user_pool.this.id
    client_id    = aws_cognito_user_pool_client.this.id
    domain       = "${var.cognito_domain}.auth.${var.region}.amazoncognito.com"
  }
}
output "app_password_secrets" { value = { for k, v in aws_secretsmanager_secret.app_db : k => v.arn } }
output "relay_certificate_secret" { value = aws_secretsmanager_secret.relay_cert.arn }
output "migration" {
  value = {
    for mode, domain in local.migration_modes : domain => {
      task = aws_ecs_task_definition.migration[mode].arn
      network = jsonencode({
        awsvpcConfiguration = {
          subnets        = aws_subnet.private[*].id
          securityGroups = [aws_security_group.this[mode].id]
          assignPublicIp = "DISABLED"
        }
      })
    }
  }
}
