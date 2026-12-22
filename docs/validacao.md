# Validação

## Executar

Use Bash, SDK .NET 10 e Docker Compose v2. Para o teste de carga, instale o [k6](https://grafana.com/docs/k6/latest/set-up/install-k6/).

```sh
dotnet test test/FluxoCaixa.Tests --filter Category=Unit
```

Para a carga, use um projeto Compose novo e deixe livres as portas 8081 e 8082:

```sh
docker compose -p fluxo-caixa-validacao up -d --build --wait
k6 run test/carga.js
docker compose -p fluxo-caixa-validacao down -v
```

O teste prepara 180 dias de histórico. O [RNF-02](requisitos.md#não-funcionais) descreve a carga e os critérios. O teste também falha se o k6 descartar iterações.

A integração usa dois bancos descartáveis. As portas dos bancos ficam em loopback e os testes limpam tabelas em bancos cujo nome termina em `_test`.

```sh
docker compose -f compose.yaml -f test/compose.integration.yaml -p fluxo-caixa-integracao up -d --wait ledger-db consolidator-db
docker compose -p fluxo-caixa-integracao exec -T ledger-db \
  psql -v ON_ERROR_STOP=1 -U ledger -d postgres -c 'CREATE DATABASE ledger_test'
docker compose -p fluxo-caixa-integracao exec -T consolidator-db \
  psql -v ON_ERROR_STOP=1 -U consolidation -d postgres -c 'CREATE DATABASE consolidation_test'

LEDGER_TEST_DB='Host=127.0.0.1;Port=15481;Database=ledger_test;Username=ledger;Password=ledger_local_only' \
CONSOLIDATOR_TEST_DB='Host=127.0.0.1;Port=15482;Database=consolidation_test;Username=consolidation;Password=consolidation_local_only' \
dotnet test test/FluxoCaixa.Tests --filter Category=Integration

docker compose -f compose.yaml -f test/compose.integration.yaml -p fluxo-caixa-integracao down -v
```

## O que os testes cobrem

| Requisito | Evidência |
|---|---|
| RF-01 | Validação de valor e data, atomicidade do registro e da outbox, idempotência concorrente e conflito de chave. |
| RF-02 | Consulta por data, paginação e isolamento por lojista. |
| RF-03 | Valores exatos, saldo em dia sem movimento, retroatividade e deduplicação concorrente. |
| RNF-01 | Encerramento do processo HTTP do Consolidado durante novos registros, retorno com o saldo correto e reenvio após perda de resposta. A simulação de restauração repõe uma projeção antiga e confere o efeito do reenvio por ID e por saldo. |
| RNF-02 | 1.000 consultas em 20 s, 0% de perda e p95 de 2,48 ms no ensaio local com k6 2.4.0. As 100 escritas foram aceitas; a projeção avançou durante a carga e convergiu para R$ 1.375,00. |
| RNF-03 | Autenticação e isolamento locais, incluindo a credencial interna. JWT e mTLS corporativos exigem validação no alvo. |
| RNF-04 | Prontidão com e sem a tabela de saldos, métricas e retomada de reservas do relay. |

**Ambiente verificado:** SDK .NET 10.0.405 e PostgreSQL 17.12 nativo. Passaram 3 testes unitários e 8 de integração no xUnit, incluindo os cenários HTTP. O exemplo do README retornou R$ 75,00. O Compose passou na validação de configuração. A execução em contêineres e os testes na AWS seguem pendentes.
