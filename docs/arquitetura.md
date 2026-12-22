# Arquitetura

## C4 · Nível 1: contexto

```mermaid
flowchart LR
    merchant["Lojista via cliente HTTP [Pessoa]"]
    cash["Fluxo de caixa diário [Sistema]"]
    idp["Provedor de identidade OAuth2 [Sistema externo, no alvo]"]
    merchant -->|"Registra e consulta lançamentos; consulta saldo"| cash
    merchant -->|"Obtém access token no alvo"| idp
    cash -->|"Obtém chaves públicas para verificar JWT no alvo"| idp
```

## C4 · Nível 2: contêineres

```mermaid
flowchart LR
    user["Lojista via cliente HTTP"]
    subgraph system["Fluxo de caixa diário"]
      direction LR
      edge["API Gateway [no alvo]"]
      ledger["API de Lançamentos [C# / ASP.NET Core]"]
      ldb[("PostgreSQL Lançamentos")]
      worker["Relay de Lançamentos [worker .NET]"]
      cons["API de Consolidado [C# / ASP.NET Core]"]
      cdb[("PostgreSQL Consolidado")]
    end
    user -->|"HTTPS + access token"| edge
    edge -->|"Registra e consulta movimentos"| ledger
    edge -->|"Consulta saldo"| cons
    ledger -->|"INSERT lançamento + outbox"| ldb
    worker -->|"Busca pendentes e registra confirmação"| ldb
    worker -->|"Evento HTTPS v1 com mTLS"| cons
    cons -->|"Lê saldos e atualiza projeção + inbox"| cdb
```

No Compose, o cliente usa JWT de acesso local nas portas 8081 e 8082 em loopback. O relay usa HTTPS mTLS na porta interna 8443, inacessível pelas portas públicas. O relay pertence ao domínio de Lançamentos.

## Caminho crítico e recuperação

```mermaid
sequenceDiagram
    participant C as Cliente
    participant L as Lançamentos
    participant BD as Banco Lançamentos
    participant W as Relay
    participant R as Consolidado
    participant P as Banco Consolidado
    C->>L: POST lançamento + chave idempotente
    L->>BD: Commit do lançamento e da outbox
    BD-->>L: Commit concluído
    L-->>C: 201 com identificador
    W->>BD: Reserva item e libera locks antes da rede
    W->>R: Envia evento com ID estável
    alt Consolidado indisponível
      W->>BD: Adia tentativa; evento permanece
    else Evento recebido
      R->>P: Deduplica na inbox e agrega em uma transação
      P-->>R: Commit concluído ou evento já processado
      alt Confirmação recebida
        R-->>W: 204
        W->>BD: Marca entrega confirmada
      else Confirmação perdida após o commit
        W->>BD: Agenda nova tentativa com o mesmo ID
      end
    end
```

O relay reserva cada lote por 15 s com `FOR UPDATE SKIP LOCKED` e encerra a transação antes da chamada HTTP. Se o processo cair, o lote volta à fila quando a reserva expirar. O `lease_token` impede que uma resposta atrasada confirme uma entrega reservada por outro processo. Em caso de falha, a espera entre tentativas cresce até 30 s. O relay marca a entrega ao receber HTTP 204.

A inbox garante um único efeito por evento, inclusive se a resposta ao relay se perder após o commit. Um reenvio com o mesmo ID e conteúdo divergente resulta em 409, preservando os totais e permitindo investigar a inconsistência. Durante a queda, Lançamentos continua gravando enquanto seu banco estiver disponível e tiver espaço. O saldo fica atrasado.

## Topologia e implantação em produção

```mermaid
flowchart TB
    client["Cliente do lojista"]
    cognito["Cognito User Pool / OAuth2"]
    api["API Gateway REST regional + AWS WAF"]
    subgraph VPC["VPC com sub-redes privadas em duas zonas"]
      link["VPC Link V2"]
      alb["ALB interno: 443 gateway e 8443 relay com mTLS"]
      ledger["ECS Fargate: Lançamentos"]
      relay["ECS Fargate: Relay"]
      report["ECS Fargate: Consolidado"]
      ld[("RDS PostgreSQL Multi-AZ · Lançamentos")]
      cd[("RDS PostgreSQL Multi-AZ · Consolidado")]
    end
    client -->|"OAuth2"| cognito
    client -->|"HTTPS + JWT"| api
    api -->|"Obtém chaves para validar o token"| cognito
    api --> link --> alb
    alb -->|"Rotas públicas de lançamentos"| ledger
    alb -->|"Consulta autorizada ou evento autenticado"| report
    ledger -->|"TLS"| ld
    relay -->|"TLS"| ld
    relay -->|"HTTPS mTLS :8443"| alb
    report -->|"TLS"| cd
```

- **Rede e disponibilidade.** O API Gateway concentra a autorização pública e chega ao ALB interno pelo VPC Link V2. No Fargate, as APIs e o relay contínuo usam a mesma imagem e escalam separadamente. A AWS gerencia os servidores. Cada serviço Fargate começa com duas tarefas em zonas diferentes; dimensionamento depende de um teste de carga no alvo. Cada domínio usa um RDS Multi-AZ em rede privada para isolar falhas de banco e restaurar o Consolidado separadamente. Regras de rede permitem acesso de Lançamentos e relay somente ao seu banco e de Consolidado somente ao seu.
- **Implantação.** Publique a imagem no ECR e promova para produção o mesmo digest aprovado em validação. Aplique alterações de schema compatíveis com a versão em uso e com a nova. O ECS troca as tarefas gradualmente. Habilite o circuit breaker com rollback para reverter uma implantação que falhe nas checagens de saúde. Após a troca, confira a gravação, a consulta e a drenagem da outbox. Ao mudar o contrato do evento, atualize o consumidor antes do produtor.
- **Escala.** Aumente as réplicas se a API for o gargalo e o banco tiver margem de conexões. Limite o pool por tarefa. Use a idade do evento pendente mais antigo para dimensionar o relay, e a taxa de consultas e a latência para dimensionar o Consolidado. Meça o custo da consulta conforme o histórico crescer. A projeção por dia já evita recalcular cada lançamento; comece com leitura direta e reavalie cache externo com os resultados de carga.

A aplicação tem modos explícitos local e AWS. No modo local, JwtBearer valida o token assinado pela chave gerada no script e Kestrel exige certificado cliente na porta 8443. Em AWS, JwtBearer valida JWT RS256 contra a autoridade Cognito, `client_id`, `token_use=access` e escopo; a associação entre `sub` e lojista vem de configuração administrada no servidor. O ALB valida o certificado de cliente, encaminha a identidade verificada na rota privada e a tarefa aceita apenas o sujeito autorizado na porta interna. As tarefas devem aceitar tráfego exclusivamente do ALB nessa porta. O relay valida TLS do servidor e apresenta seu certificado. A aplicação exige SSL Mode=VerifyFull para RDS.

## Segurança corporativa

| Limite | Controle na arquitetura-alvo | Implementação local |
|---|---|---|
| Cliente → API pública | HTTPS. Cognito emite access JWT via OAuth2. Para cliente interativo, Authorization Code com PKCE. Métodos do gateway exigem escopos de leitura/escrita de lançamentos ou leitura de saldo; os serviços validam assinatura, emissor, expiração, tipo de token, cliente/audiência configurados e vínculo do principal ao lojista solicitado. | JWT HS256 emitido localmente por ferramenta de demonstração com chave aleatória, validação de assinatura, emissor, audiência, prazo, tipo, escopos e lojista. |
| Proteção das APIs | WAF no estágio regional, limites de taxa e corpo, validação de entrada e erros com código e identificador. O listener 443 encaminha apenas os métodos e caminhos públicos. | Desserialização estrita, validação em C#, consultas parametrizadas e erros com código e identificador. Health e métricas escutam na mesma porta local; a porta só é publicada em loopback. |
| Relay → Consolidado | Listener privado 8443 com mTLS em modo de verificação, CA dedicada e rotação/revogação de certificados. Na porta 8443, o ALB aceita conexões do grupo de segurança do relay, verifica o certificado e encaminha apenas o POST interno. | HTTPS mTLS real em listener privado 8443; cadeia de CA própria, usos de certificado, sujeito do relay e nome do servidor verificados. Rede de eventos privada. |
| Persistência | TLS com verificação de certificado nas conexões aos bancos; dados do RDS criptografados com chave KMS; credenciais em Secrets Manager com rotação. Papéis distintos para API, relay e migrações, com permissões por tabela e menor privilégio. Backup criptografado e teste de restauração. | Dois bancos privados do Compose. Credenciais locais sintéticas. |

## Operação e falhas

| Sinal | Onde observar | O que fazer em caso de desvio |
|---|---|---|
| Disponibilidade e erros por rota | `/readyz` verifica acesso às tabelas usadas pelo serviço; histograma `http_request_duration_seconds` com rota, método e status em `/metrics`, via prometheus-net. No alvo, coleta privada, alarmes e painéis, incluindo respostas do gateway. | Use a prontidão para rotear tráfego por serviço. Se os erros subirem, compare a taxa por rota com a latência e a saúde do banco daquele serviço. |
| Atraso de projeção | Logs `relay_batch` e consulta abaixo. No alvo, alerte quando a idade do item pendente mais antigo superar o limite de atraso acordado com o negócio. | Verifique o destino e as credenciais. Se o serviço estiver fora, o relay reprocessa após o retorno. Em rejeições persistentes, corrija o contrato e preserve os eventos aceitos. |
| Capacidade e integridade | Tempo de consulta, conexões e armazenamento por banco. Logs estruturados sem tokens ou valores de lançamentos. No alvo, propagar IDs de correlação no gateway e nas chamadas privadas, revisar pendências antigas e comparar movimentos do ledger com projeção. | Se o saldo divergir, compare a projeção com os lançamentos do mesmo lojista e dia. |

Consulta local de atraso na outbox:

```sh
docker compose exec -T ledger-db psql -U ledger -d ledger -c \
  "SELECT count(*) AS pendentes, now() - min(created_at) AS idade_mais_antiga FROM ledger_outbox WHERE delivered_at IS NULL;"
```

## Restauração do Consolidado no alvo

Mantenha Lançamentos disponível e suspenda a entrega do relay e a consulta pública de saldo. Restaure inbox e totais no mesmo ponto. O RDS cria uma instância nova: aponte a conexão do Consolidado para o novo endpoint, reinicie as tarefas e verifique a prontidão antes de retomar o relay. Recoloque na fila os eventos já confirmados, preservando seus IDs. Em produção, reenvie em lotes os IDs ausentes na inbox e acompanhe a carga no banco de Lançamentos. O ensaio local usa a fila inteira:

```sql
UPDATE ledger_outbox
SET delivered_at = NULL, lease_token = NULL, next_attempt_at = now()
WHERE delivered_at IS NOT NULL;
```

Retome o relay. A inbox preserva os eventos já presentes no backup e aplica os demais. Para liberar o saldo, fixe um corte do histórico de Lançamentos e tire uma leitura consistente da inbox e dos totais. Confirme que todos os IDs do corte estão na inbox. Para cada lojista e dia, compare créditos, débitos e contagens do extrato de Lançamentos filtrado pelos IDs dessa leitura com os totais projetados. Preserve as linhas já entregues da outbox para permitir o reenvio.

Referências da arquitetura-alvo: [VPC Link V2 para REST APIs](https://docs.aws.amazon.com/apigateway/latest/developerguide/private-integration.html), [Cognito como autorizador](https://docs.aws.amazon.com/apigateway/latest/developerguide/apigateway-integrate-with-cognito.html), [verificação mTLS no ALB](https://docs.aws.amazon.com/elasticloadbalancing/latest/application/configuring-mtls-with-elb.html) e [restauração pontual do RDS](https://docs.aws.amazon.com/AmazonRDS/latest/UserGuide/USER_PIT.html).
