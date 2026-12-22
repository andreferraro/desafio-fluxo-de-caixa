# Validação

## Executar

Use Bash, OpenSSL, SDK .NET 10 e Docker Compose v2. Para o teste de carga, instale o [k6](https://grafana.com/docs/k6/latest/set-up/install-k6/).

```sh
dotnet test test/FluxoCaixa.Tests --filter Category=Unit
```

Para a carga, use um projeto Compose novo e deixe livres as portas 8081 e 8082. Gere as credenciais de demonstração com `bash scripts/local-security.sh` caso ainda não existam.

```sh
docker compose -p fluxo-caixa-validacao up -d --build --wait
TOKEN_LOJA_DEMO=$(docker compose -p fluxo-caixa-validacao exec -T ledger dotnet FluxoCaixa.dll token loja-demo) \
  LOAD_SECONDS=60 k6 run --summary-export k6.json test/carga.js
docker compose -p fluxo-caixa-validacao down -v
```

A carga prepara 180 dias de histórico. O [RNF-02](requisitos.md#não-funcionais) define a taxa e os critérios. O teste reprova iterações descartadas e verifica o saldo durante a carga e após a convergência.

A integração usa dois bancos descartáveis, com nomes terminados em `_test`. O override expõe as portas dos bancos somente em loopback. Os testes geram JWT e certificados de teste e iniciam processos .NET reais.

```sh
docker compose -f compose.yaml -f test/compose.integration.yaml -p fluxo-caixa-integracao up -d --wait ledger-db consolidator-db
docker compose -p fluxo-caixa-integracao exec -T ledger-db \
  psql -v ON_ERROR_STOP=1 -U ledger -d postgres -c 'CREATE DATABASE ledger_test'
docker compose -p fluxo-caixa-integracao exec -T consolidator-db \
  psql -v ON_ERROR_STOP=1 -U consolidation -d postgres -c 'CREATE DATABASE consolidation_test'

export LEDGER_TEST_DB='Host=127.0.0.1;Port=15481;Database=ledger_test;Username=ledger;Password=ledger_local_only'
export CONSOLIDATOR_TEST_DB='Host=127.0.0.1;Port=15482;Database=consolidation_test;Username=consolidation;Password=consolidation_local_only'
dotnet restore test/FluxoCaixa.Tests --locked-mode
dotnet build test/FluxoCaixa.Tests --no-restore
dotnet test test/FluxoCaixa.Tests --no-build --logger trx --results-directory TestResults

dotnet tool install --tool-path .tools coverlet.console --version 10.1.1
.tools/coverlet test/FluxoCaixa.Tests/bin/Debug/net10.0/FluxoCaixa.Tests.dll \
  --target dotnet --targetargs 'test test/FluxoCaixa.Tests --no-build --logger trx --results-directory TestResults' \
  --include '[FluxoCaixa]*' --format cobertura --format json --output TestResults/coverage/

docker compose -f compose.yaml -f test/compose.integration.yaml -p fluxo-caixa-integracao down -v
```

Os comandos `down -v` removem somente os volumes dos projetos descartáveis indicados.

## Evidências por requisito

| Requisito | Cenários verificados |
|---|---|
| RF-01 | Validação de centavos, data, direção, UUID e JSON estrito; rollback registro/outbox; idempotência concorrente, por loja e conflito de conteúdo; HTTP 503 durante lock real, registro ausente e repetição com mesma chave após liberação. |
| RF-02 | Consulta vazia e por data/lojista, paginação, parâmetros e isolamento. |
| RF-03 | Créditos e débitos exatos, abertura, fechamento, saldo negativo, dia sem movimento e retroatividade; concorrência, duplicata idêntica e conflito de evento. |
| RNF-01 | Processo HTTP do Consolidado interrompido; 22 registros aceitos e conciliados por ID, total e quantidade após retorno; perda de confirmação, resposta de erro, reservas concorrentes e expiração; restauração simulada. |
| RNF-02 | 3.000 consultas em 60 s (taxa configurada de 50/s) e 300 créditos simultâneos (5/s), 180 dias de histórico, conferência dos valores nas consultas e no saldo final. |
| RNF-03 | JWT com assinatura, emissor, audiência, prazo, tipo, escopo e lojista inválidos; mTLS com CA, certificado, identidade e hostname incorretos, certificado expirado e tentativa de ingerir eventos pela porta pública. Teste do vínculo administrado e do limite interno no modo AWS. |
| RNF-04 | Readiness com tabela e coluna ausentes, HTTP 503, 404 estruturado, métricas HTTP e retomada da outbox. |

## Resultados locais

Em 22/12/2026, SDK .NET 10.0.405, PostgreSQL 17.12 nativo e k6 2.4.0. O build passou sem avisos ou erros.

- **21 testes xUnit aprovados** (4 unitários e 17 de integração). [Resultado por caso](evidencias/testes-nativos.json).
- **Cobertura Coverlet 10.1.1:** 664/732 linhas (90,71%), 305/430 ramos (70,93%) e 96,96% de métodos. O relatório inclui o assembly FluxoCaixa, inclusive código gerado por regex e processos HTTP executados. O encerramento abrupto no cenário de queda pode impedir que o processo derradeiro grave hits; outros processos são encerrados de forma cooperativa. [Relatório Cobertura](evidencias/coverage.cobertura.xml).
- **Carga:** 3.000 consultas, nenhuma perdida ou descartada, p95 de 3,39 ms; 300 novos créditos aceitos, 299 leituras com projeção em avanço. Ao final, 660 eventos aplicados, zero pendências e saldo conciliado de R$ 1.425,00. A integração relay–Consolidado usou mTLS real. [Métricas k6](evidencias/k6-nativo.json).

A cobertura mede execução do código e complementa os cenários de negócio. O resultado local é evidência do cenário descrito, não um SLA de produção.

## Infraestrutura

A configuração Compose foi validada. O [workflow de validação](https://github.com/andreferraro/desafio-fluxo-de-caixa/actions/workflows/validation.yml) executa testes, recuperação via Docker Compose, carga e validação de Terraform em runner com Docker Engine, sem credenciais AWS. O desenho AWS possui IaC e procedimento de bootstrap em `infra/aws`; provisionamento, integração real com Cognito, WAF/ALB, RDS Multi-AZ e operação de failover requerem conta, custo e ambiente autorizado. Não foram implantados recursos AWS neste desafio.
