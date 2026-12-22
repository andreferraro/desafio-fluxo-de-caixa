resource "aws_cognito_user_pool" "this" {
  name = var.name
  admin_create_user_config { allow_admin_create_user_only = true }
  mfa_configuration = "OFF"
  password_policy {
    minimum_length    = 12
    require_uppercase = true
    require_lowercase = true
    require_numbers   = true
    require_symbols   = true
  }
}
resource "aws_cognito_resource_server" "this" {
  identifier   = "caixa"
  name         = "Fluxo de caixa"
  user_pool_id = aws_cognito_user_pool.this.id
  scope {
    scope_name        = "entries:read"
    scope_description = "Consulta de lançamentos"
  }
  scope {
    scope_name        = "entries:write"
    scope_description = "Registro de lançamentos"
  }
  scope {
    scope_name        = "balances:read"
    scope_description = "Consulta de saldo"
  }
}
resource "aws_cognito_user_pool_client" "this" {
  name                                 = "${var.name}-web"
  user_pool_id                         = aws_cognito_user_pool.this.id
  generate_secret                      = false
  allowed_oauth_flows_user_pool_client = true
  allowed_oauth_flows                  = ["code"]
  allowed_oauth_scopes                 = concat(["openid"], aws_cognito_resource_server.this.scope_identifiers)
  callback_urls                        = ["http://localhost:8080/callback"]
  supported_identity_providers         = ["COGNITO"]
  prevent_user_existence_errors        = "ENABLED"
  access_token_validity                = 15
  token_validity_units { access_token = "minutes" }
}
resource "aws_cognito_user_pool_domain" "this" {
  domain       = var.cognito_domain
  user_pool_id = aws_cognito_user_pool.this.id
}
