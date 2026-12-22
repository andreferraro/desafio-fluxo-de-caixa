# Validação da arquitetura-alvo na AWS

A IaC descreve o ambiente isolado de avaliação: API Gateway REST regional com Cognito e WAF, VPC Link V2 para ALB interno, listeners separados 443 e 8443 (mTLS), duas zonas, ECS Fargate com três serviços independentes e dois RDS PostgreSQL 17 Multi-AZ criptografados. Os bancos ficam privados e exigem TLS com verificação de certificado. O ECS recebe segredos por identidades de execução distintas, e as migrações usam credenciais próprias de administração. O ALB termina TLS e reencaminha por HTTP nas sub-redes privadas; essa fronteira é protegida pelos grupos de segurança e listeners. Se a política do banco exigir TLS também no trecho ALB–tarefa, é necessário configurar os targets HTTPS e rever os certificados/identidade nos processos.

A conta AWS não foi acessada e nenhum recurso foi provisionado nesta entrega. Validação estática da configuração não comprova implantação em runtime.

## 1. Pré-requisitos e validação sem credenciais

- Terraform 1.13.5, provider AWS 6.69.0 fixado no lock, AWS CLI v2, Docker com BuildKit, jq, OpenSSL.
- Conta e permissões para uma stack de avaliação, somente após autorização explícita de custo. Revise região e quotas.
- Certificado público ACM válido na região para FQDN sob controle da organização. A zona privada Route 53 resolve esse FQDN para o ALB; o certificado permite verificar o servidor no gateway e no relay.
- Bundle PEM de CA dedicada à identidade relay em bucket S3 privado acessível pelo ELB, e certificado cliente PFX emitido por essa CA, com EKU clientAuth e subject configurado. Nunca publique a chave privada. Para demonstração AWS, use uma CA descartável exclusiva e certificado de curta duração, diferentes dos de produção.
- Verifique se a conta tem a role de logs de API Gateway configurada na região: `aws apigateway get-account --region us-east-1 --query cloudwatchRoleArn --output text`. A associação da role é configuração regional da conta e não deve ser sobrescrita pela stack. Se ausente, o administrador deve configurá-la antes de aplicar (veja [documentação](https://docs.aws.amazon.com/apigateway/latest/developerguide/set-up-access-logging.html)).

```sh
cd infra/aws
terraform fmt -check -recursive
terraform init -backend=false -input=false
terraform validate
```

A CI executa esses comandos sem credenciais, além dos testes e do Compose. O resultado deve ser consultado no workflow da revisão correspondente. A disponibilidade do provider e do Docker Engine é necessária para repetir a prova.

## 2. Implantação em duas fases (somente conta de avaliação)

A primeira fase cria recursos com serviços ECS em zero tarefas. A segunda publica imagens, define segredos, executa a migração e habilita as tarefas. Isso evita inicializar APIs antes do schema e das credenciais.

Copie `terraform.tfvars.example` para `terraform.tfvars`, substitua FQDN, ARN ACM, bucket/key e prefixo Cognito pelo ambiente autorizado. Mantenha `enable_services = false`. Os controles de limpeza nesta stack (RDS sem proteção contra exclusão e sem snapshot final; ECR removível) destinam-se a dados sintéticos e descartáveis. Para produção, habilite proteção contra exclusão, snapshot final e requisitos formais de recuperação.

```sh
terraform init -input=false
terraform plan -out=initial.tfplan
# Após revisar o plano e o orçamento:
terraform apply initial.tfplan
REGION=$(terraform output -raw region)
CLUSTER=$(terraform output -raw cluster)
APP_REPO=$(terraform output -json ecr | jq -r .app)
MIG_REPO=$(terraform output -json ecr | jq -r .migration)
REGISTRY=${APP_REPO%%/*}
TAG=$(git rev-parse --short HEAD)
aws ecr get-login-password --region "$REGION" | docker login --username AWS --password-stdin "$REGISTRY"
cd ../..
docker build --platform linux/amd64 -t "$APP_REPO:$TAG" .
docker build --platform linux/amd64 -f infra/aws/migration.Dockerfile -t "$MIG_REPO:$TAG" .
docker push "$APP_REPO:$TAG"
docker push "$MIG_REPO:$TAG"
cd infra/aws
APP_DIGEST=$(aws ecr describe-images --region "$REGION" --repository-name "${APP_REPO#*/}" --image-ids imageTag="$TAG" --query 'imageDetails[0].imageDigest' --output text)
MIG_DIGEST=$(aws ecr describe-images --region "$REGION" --repository-name "${MIG_REPO#*/}" --image-ids imageTag="$TAG" --query 'imageDetails[0].imageDigest' --output text)
```

O Dockerfile fixa os digests das imagens .NET e o checksum do bundle público RDS. Ao atualizar runtime ou certificados RDS, revise os digests e rotação do bundle.

### Segredos

Use um diretório temporário privado e arquivos em vez de imprimir valores no terminal. Defina previamente `RELAY_PFX` e `RELAY_PFX_PASSWORD_FILE` como caminhos de arquivos autorizados, com senha PFX sem quebra de linha. As senhas de demonstração Compose não são usadas na AWS.

```sh
SECDIR=$(mktemp -d)
chmod 700 "$SECDIR"
trap 'rm -rf "$SECDIR"' EXIT
umask 077
for mode in ledger relay consolidator; do
  openssl rand -hex 24 | tr -d '\n' > "$SECDIR/$mode.password"
  secret=$(terraform output -json app_password_secrets | jq -r --arg m "$mode" '.[$m]')
  aws secretsmanager put-secret-value --region "$REGION" --secret-id "$secret" --secret-string "file://$SECDIR/$mode.password" >/dev/null
done
base64 -w0 "$RELAY_PFX" > "$SECDIR/relay.b64"
jq -n --rawfile pfx "$SECDIR/relay.b64" --rawfile password "$RELAY_PFX_PASSWORD_FILE" '{pfx:$pfx,password:$password}' > "$SECDIR/relay.json"
aws secretsmanager put-secret-value --region "$REGION" --secret-id "$(terraform output -raw relay_certificate_secret)" --secret-string "file://$SECDIR/relay.json" >/dev/null
```

A substituição das senhas dos roles requer nova migração/rotação coordenada e reinício de tarefas; Secrets Manager injeta valores na inicialização e não atualiza um processo pré-existente automaticamente.

### Identidade do lojista

Crie um usuário sintético pelo console administrativo Cognito, sem e-mail externo; estabeleça senha e obtenha o atributo `sub`. O cliente OAuth usa Authorization Code com PKCE. O pool/admin e mapeamento de `sub` são controlados pelo administrador; não se aceita lojista fornecido por claim autoeditável. Para produção, use a identidade e política de MFA da organização (o pool de avaliação não tem MFA).

```sh
POOL=$(terraform output -json cognito | jq -r .user_pool_id)
SUB=$(aws cognito-idp admin-get-user --region "$REGION" --user-pool-id "$POOL" --username usuario-validacao --query 'UserAttributes[?Name==`sub`].Value|[0]' --output text)
jq -n --arg app "$APP_DIGEST" --arg migration "$MIG_DIGEST" --arg sub "$SUB" \
  '{app_image_digest:$app,migration_image_digest:$migration,tenant_by_subject:{($sub):"loja-demo"},enable_services:false}' > revision.auto.tfvars.json
terraform plan -out=images.tfplan
terraform apply images.tfplan
```

### Migração de schemas privados

A imagem de migração usa os mesmos scripts SQL do repositório e o bundle RDS verificado. Apenas as tarefas temporárias recebem credenciais do administrador geradas pelo RDS. Elas criam os roles de aplicação separados e concessões por tabela; os serviços recebem somente a senha do role pertinente.

```sh
for domain in ledger consolidation; do
  config=$(terraform output -json migration | jq -c --arg d "$domain" '.[$d]')
  out=$(aws ecs run-task --region "$REGION" --cluster "$CLUSTER" --launch-type FARGATE --platform-version 1.4.0 \
    --task-definition "$(jq -r .task <<<"$config")" \
    --network-configuration "$(jq -r .network <<<"$config")")
  test "$(jq '.failures|length' <<<"$out")" = 0
  task=$(jq -er '.tasks[0].taskArn' <<<"$out")
  aws ecs wait tasks-stopped --region "$REGION" --cluster "$CLUSTER" --tasks "$task"
  result=$(aws ecs describe-tasks --region "$REGION" --cluster "$CLUSTER" --tasks "$task")
  test "$(jq -er '.tasks[0].containers[]|select(.name=="migration").exitCode' <<<"$result")" = 0
done
terraform plan -var enable_services=true -out=services.tfplan
terraform apply services.tfplan
aws ecs wait services-stable --region "$REGION" --cluster "$CLUSTER" --services ledger relay consolidator
```

O deploy promove o mesmo digest e só conta como estável quando os targets de API estão saudáveis. O relay é validado funcionalmente pela entrega, pois não expõe endpoint HTTP. A porta interna do Consolidado é um target separado, com healthcheck na porta pública privada de tarefa 8082. Alterações de esquema posteriores precisam ser compatíveis com as versões antes/durante rolling deploy.

## 3. Prova de aceitação no alvo

Obtenha um access token JWT do usuário sintético no fluxo Cognito com PKCE e escopos `caixa/entries:read caixa/entries:write caixa/balances:read`; configure-o temporariamente em `TOKEN` sem armazenar no Git. Use a URL de API retornada por `terraform output -raw api_url`. Reutilize os contratos e payloads documentados no README.

- Confirme os serviços ECS estáveis, os dois bancos Multi-AZ/privados e a associação do WAF. Registre configuração e contagem dos targets saudáveis.
- Valide 401 sem token e rejeição de um token com escopo insuficiente. Com token autorizado, confirme POST 201, replay 200 / mesmo ID e GET saldo/extrato. Valide que o lojista associado no mapa não acessa outro lojista.
- Em janela descartável, reduza Consolidado a zero tarefas, registre operações com chaves novas no Ledger e confirme retorno de 201. Restaure a contagem, aguarde serviço estável e comprove saldo conciliado. O sucesso do fluxo relay → listener 8443 → Consolidado comprova a conexão com certificado, segundo o desenho; a prova negativa AWS deve testar no listener privado conexão sem certificado e com CA não confiável, em um cliente de teste no grupo de segurança permitido para relay. O teste HTTP público contra `/internal/v1/entries` deve ser negado.
- Registre duração, perda de consultas e resultado financeiro na mesma janela de carga descrita em `docs/validacao.md`, ajustando os endpoints para o gateway.
- No CloudWatch, confira logs do gateway e das tarefas, incluindo IDs de requisição, status e latência. O tráfego público não expõe /metrics ou endpoints internos.
- Se autorizado, teste failover RDS separadamente; não inferir resultado a partir do estado Multi-AZ. Documente RTO/RPO medidos.

Não declare AWS validada antes de executar esses cenários. A configuração da IaC e os mecanismos locais são evidências distintas.

## 4. Limpeza e estimativa de custo

Após registrar as evidências, destrua apenas esta stack descartável. Revise a lista de recursos primeiro:

```sh
terraform plan -destroy -out=destroy.tfplan
terraform apply destroy.tfplan
terraform state list
```

Confirme ausência de recursos próprios da stack e monitore cobrança. Certificado ACM, bucket/bundle de CA e configuração regional de logs são pré-requisitos existentes e permanecem. A zona privada criada pela stack é removida. Separe a conta de validação da de produção.

Referência aproximada em **us-east-1**, 2–4 horas, dados sintéticos, sem domínio novo, sem créditos e sem impostos:

| Recurso | Valor unitário aproximado | Custo fixo/h |
|---|---:|---:|
| ECS Fargate, 6 tarefas x 0,5 vCPU/1 GB | 0,04048 USD/vCPU-h + 0,004445 USD/GB-h | 0,148 |
| RDS PostgreSQL 2 x db.t4g.small Multi-AZ | 0,065 USD/h por banco | 0,130 |
| RDS gp3 Multi-AZ, 2 x 20 GB | 0,230 USD/GB-mês | 0,013 |
| Dois NAT + dois IPv4 públicos | 0,045 USD/h por NAT + 0,005 USD/h por IP | 0,100 |
| ALB + 1 LCU/h + trust store | 0,0225 + 0,008 + 0,0056 USD/h | 0,036 |
| WAF e seis segredos | prorrateado | ~0,013 |
| **Total horário de referência** | | **~0,44 USD/h** |

Referência de 0,88–1,76 USD para 2–4 horas, mais cerca de 0,50 USD de zona DNS mensal, ECR, tráfego NAT, logs, requisições, possíveis arredondamentos e tempo de provisionamento/destruição. O Cognito depende de usuários ativos e plano; a estimativa pressupõe um usuário sintético, sem extras. Para a janela de prova, reservar teto operacional de US$10–15 e monitorar até a limpeza, sem tratar esse valor como garantia de bloqueio automático. RDS pode cobrar mínimo de tempo, NAT e ALB têm granularidades próprias. Estimar novamente se região, volume, domínio ou duração mudarem.

O ensaio proposto usa .NET, PostgreSQL, Terraform CLI e Docker Engine/Compose, sem aquisição de licença comercial adicional para a execução descrita. Ferramentas corporativas licenciadas e modalidades de licenciamento da empresa ficam fora desta estimativa.

Fontes oficiais consultadas: [AWS Price List RDS us-east-1 (18/12/2026)](https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/AmazonRDS/current/us-east-1/index.json), [RDS](https://aws.amazon.com/rds/postgresql/pricing/), [Fargate](https://aws.amazon.com/fargate/pricing/), [VPC/NAT](https://aws.amazon.com/vpc/pricing/), [ALB](https://aws.amazon.com/elasticloadbalancing/pricing/), [WAF](https://aws.amazon.com/waf/pricing/), [API Gateway](https://aws.amazon.com/api-gateway/pricing/), [Secrets Manager](https://aws.amazon.com/secrets-manager/pricing/), [Route 53](https://aws.amazon.com/route53/pricing/).

Referências de configuração: [REST VPC Link V2](https://docs.aws.amazon.com/apigateway/latest/developerguide/private-integration.html), [integração HTTPS](https://docs.aws.amazon.com/apigateway/latest/developerguide/set-up-private-integration.html), [Cognito authorizer](https://docs.aws.amazon.com/apigateway/latest/developerguide/apigateway-integrate-with-cognito.html), [ALB mTLS](https://docs.aws.amazon.com/elasticloadbalancing/latest/application/configuring-mtls-with-elb.html).
