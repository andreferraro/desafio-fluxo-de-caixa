# Fluxo de caixa diário

**Lançamentos** registra créditos e débitos em PostgreSQL. **Consolidado** calcula o saldo por dia. O relay entrega os lançamentos confirmados em segundo plano, então o lojista pode registrar movimentos mesmo com o Consolidado fora do ar. As duas APIs usam C# e ASP.NET Core.

## Rodar localmente

Use Docker com Compose v2, OpenSSL e Bash (Git Bash ou WSL no Windows). Gere as credenciais locais e execute na raiz:

```sh
bash scripts/local-security.sh
docker compose up -d --build --wait
curl -fsS http://localhost:8081/readyz
curl -fsS http://localhost:8082/readyz
```

As APIs públicas ficam acessíveis só nesta máquina. A comunicação do relay usa HTTPS com mTLS em rede privada. O exemplo usa JWT assinado com chave aleatória de demonstração, certificado de curta duração e uma base vazia.

```sh
TOKEN=$(docker compose exec -T ledger dotnet FluxoCaixa.dll token loja-demo)
LAN=http://localhost:8081/v1/merchants/loja-demo
CON=http://localhost:8082/v1/merchants/loja-demo

curl -fsS -X POST "$LAN/entries" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: 9bea7d4f-50e9-4949-ad25-0c5e04d467c8' \
  -d '{"businessDate":"2026-12-01","direction":"CREDIT","amountMinor":"10000"}'

curl -fsS -X POST "$LAN/entries" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: 52dc976e-0c87-4c2c-8ca3-b0fbfc7490ce' \
  -d '{"businessDate":"2026-12-01","direction":"DEBIT","amountMinor":"2500"}'

curl -fsS -H "Authorization: Bearer $TOKEN" "$LAN/entries?date=2026-12-01"
curl -fsS -H "Authorization: Bearer $TOKEN" "$CON/daily-balances/2026-12-01"
```

Quando o relay entregar os dois lançamentos, o Consolidado retorna `entryCount: "2"` e `closingBalanceMinor: "7500"` (R$ 75,00). Se aparecer um saldo parcial, repita a consulta. Repetir um POST com a mesma chave e os mesmos dados devolve o lançamento original.

Use `docker compose down` para encerrar e preservar os dados. O comando `docker compose down -v` apaga os dados locais. Os certificados locais expiram em sete dias. Com os contêineres parados, renomeie a pasta `.local-security` e gere novas credenciais com o script; preserve os volumes.

### Atualização da versão anterior

Para uma demonstração nova, use outro nome de projeto Compose e portas livres. Se precisar preservar lançamentos da versão anterior, mantenha o volume do ledger: pare o relay e o Consolidado, faça backup dos dois bancos, remova somente `projection_inbox` e `daily_totals` do banco do Consolidado após backup confirmado, recrie-as com `db/consolidator.sql` e reenvie os IDs confirmados (preserve as duas tabelas do ledger e seu volume) conforme [restauração do Consolidado](docs/arquitetura.md#restauração-do-consolidado-no-alvo). Confira IDs e valores antes de liberar a consulta. O schema anterior do Consolidado torna a prontidão indisponível até a atualização. A inicialização SQL do PostgreSQL roda apenas em volumes novos.

## Documentação e testes

- [Requisitos, domínios e contratos](docs/requisitos.md)
- [C4, arquitetura-alvo, segurança e operação](docs/arquitetura.md)
- [Decisões arquiteturais (ADRs)](docs/decisoes.md)
- [Como rodar os testes e evidências](docs/validacao.md)
- [Infraestrutura AWS declarativa e procedimento de implantação](infra/aws/README.md)
