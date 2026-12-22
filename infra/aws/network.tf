resource "aws_vpc" "this" {
  cidr_block           = "10.201.0.0/16"
  enable_dns_support   = true
  enable_dns_hostnames = true
}
resource "aws_internet_gateway" "this" { vpc_id = aws_vpc.this.id }
resource "aws_subnet" "public" {
  count             = 2
  vpc_id            = aws_vpc.this.id
  availability_zone = var.availability_zones[count.index]
  cidr_block        = cidrsubnet(aws_vpc.this.cidr_block, 8, count.index)
}
resource "aws_subnet" "private" {
  count             = 2
  vpc_id            = aws_vpc.this.id
  availability_zone = var.availability_zones[count.index]
  cidr_block        = cidrsubnet(aws_vpc.this.cidr_block, 8, count.index + 10)
}
resource "aws_route_table" "public" {
  vpc_id = aws_vpc.this.id
  route {
    cidr_block = "0.0.0.0/0"
    gateway_id = aws_internet_gateway.this.id
  }
}
resource "aws_route_table_association" "public" {
  count          = 2
  subnet_id      = aws_subnet.public[count.index].id
  route_table_id = aws_route_table.public.id
}
resource "aws_eip" "nat" {
  count  = 2
  domain = "vpc"
}
resource "aws_nat_gateway" "this" {
  count         = 2
  allocation_id = aws_eip.nat[count.index].id
  subnet_id     = aws_subnet.public[count.index].id
  depends_on    = [aws_internet_gateway.this]
}
resource "aws_route_table" "private" {
  count  = 2
  vpc_id = aws_vpc.this.id
  route {
    cidr_block     = "0.0.0.0/0"
    nat_gateway_id = aws_nat_gateway.this[count.index].id
  }
}
resource "aws_route_table_association" "private" {
  count          = 2
  subnet_id      = aws_subnet.private[count.index].id
  route_table_id = aws_route_table.private[count.index].id
}
resource "aws_security_group" "this" {
  for_each = toset(["link", "alb", "ledger", "relay", "consolidator", "db-ledger", "db-consolidation", "migration-ledger", "migration-consolidation"])
  name     = "${var.name}-${each.key}"
  vpc_id   = aws_vpc.this.id
}
locals {
  connection_rules = {
    gateway                 = { source = "link", target = "alb", port = 443 }
    event                   = { source = "relay", target = "alb", port = 8443 }
    ledger_api              = { source = "alb", target = "ledger", port = 8081 }
    consolidation_api       = { source = "alb", target = "consolidator", port = 8082 }
    consolidation_private   = { source = "alb", target = "consolidator", port = 8443 }
    ledger_db               = { source = "ledger", target = "db-ledger", port = 5432 }
    relay_db                = { source = "relay", target = "db-ledger", port = 5432 }
    consolidation_db        = { source = "consolidator", target = "db-consolidation", port = 5432 }
    migration_ledger        = { source = "migration-ledger", target = "db-ledger", port = 5432 }
    migration_consolidation = { source = "migration-consolidation", target = "db-consolidation", port = 5432 }
  }
}
resource "aws_vpc_security_group_ingress_rule" "connections" {
  for_each                     = local.connection_rules
  security_group_id            = aws_security_group.this[each.value.target].id
  referenced_security_group_id = aws_security_group.this[each.value.source].id
  ip_protocol                  = "tcp"
  from_port                    = each.value.port
  to_port                      = each.value.port
}
resource "aws_vpc_security_group_egress_rule" "connections" {
  for_each                     = local.connection_rules
  security_group_id            = aws_security_group.this[each.value.source].id
  referenced_security_group_id = aws_security_group.this[each.value.target].id
  ip_protocol                  = "tcp"
  from_port                    = each.value.port
  to_port                      = each.value.port
}
resource "aws_vpc_security_group_egress_rule" "https_dependencies" {
  for_each          = toset(["ledger", "relay", "consolidator", "migration-ledger", "migration-consolidation"])
  security_group_id = aws_security_group.this[each.key].id
  cidr_ipv4         = "0.0.0.0/0"
  ip_protocol       = "tcp"
  from_port         = 443
  to_port           = 443
  description       = "ECR, Secrets Manager, CloudWatch e chaves publicas do Cognito via NAT."
}
