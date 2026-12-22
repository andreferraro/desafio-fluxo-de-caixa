resource "aws_db_subnet_group" "this" {
  name       = var.name
  subnet_ids = aws_subnet.private[*].id
}
resource "aws_db_parameter_group" "this" {
  name   = "${var.name}-pg17"
  family = "postgres17"
  parameter {
    name         = "rds.force_ssl"
    value        = "1"
    apply_method = "pending-reboot"
  }
}
resource "aws_db_instance" "this" {
  for_each                    = local.domains
  identifier                  = "${var.name}-${each.key}"
  engine                      = "postgres"
  engine_version              = "17"
  instance_class              = var.db_class
  db_name                     = each.key
  username                    = "bootstrap_admin"
  manage_master_user_password = true
  multi_az                    = true
  allocated_storage           = 20
  storage_type                = "gp3"
  storage_encrypted           = true
  db_subnet_group_name        = aws_db_subnet_group.this.name
  parameter_group_name        = aws_db_parameter_group.this.name
  vpc_security_group_ids      = [aws_security_group.this["db-${each.key}"].id]
  publicly_accessible         = false
  backup_retention_period     = 7
  deletion_protection         = false
  skip_final_snapshot         = true
  copy_tags_to_snapshot       = true
}
resource "aws_secretsmanager_secret" "app_db" {
  for_each = local.modes
  name     = "${var.name}/db/${each.key}"
}
resource "aws_secretsmanager_secret" "relay_cert" {
  name = "${var.name}/relay-certificate"
}
resource "aws_ecr_repository" "images" {
  for_each             = toset(["app", "migration"])
  name                 = "${var.name}-${each.key}"
  image_tag_mutability = "IMMUTABLE"
  force_delete         = true
  image_scanning_configuration { scan_on_push = true }
}
resource "aws_cloudwatch_log_group" "ecs" {
  name              = "/ecs/${var.name}"
  retention_in_days = 30
}
resource "aws_cloudwatch_log_group" "api" {
  name              = "/apigateway/${var.name}"
  retention_in_days = 30
}
