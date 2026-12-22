# Requisitos, domínios e contratos

## Domínios e capacidades

| Domínio | Capacidade de negócio | Responsabilidade e fonte de verdade |
|---|---|---|
| Lançamentos | Registrar e consultar movimentos de caixa do lojista | Aceita créditos e débitos e responde pelo histórico dos registros. Mantém `ledger_entries` e `ledger_outbox`. |
| Consolidado | Consultar movimentação e saldo do dia | Recebe os eventos e mantém os totais por dia em `daily_totals`. A tabela `projection_inbox` registra os IDs e o conteúdo dos eventos já aplicados. |

Cada domínio acessa seu próprio banco.

## Funcionais e regras de negócio

| ID | Requisito refinado | Critério de aceite |
|---|---|---|
| RF-01 | Registrar crédito ou débito para um lojista e data de negócio. | Registro é persistido e devolvido com identificador. Reenvio com a mesma chave e corpo devolve o registro original; mesma chave com dados diferentes retorna 409. |
| RF-02 | Consultar os lançamentos registrados no dia, no próprio escopo. | Consulta por lojista e data retorna só os movimentos daquele dia e lojista. Permite continuar a lista pelo cursor. |
| RF-03 | Consultar o consolidado diário. | Resposta contém créditos, débitos, movimento líquido, saldo de abertura e de fechamento. |

Premissas adotadas:

- **Moeda:** BRL. Valores são inteiros em centavos, enviados e devolvidos como strings. Débitos têm valor positivo no contrato e são subtraídos no cálculo. Saldo pode ficar negativo.
- **Data:** o cliente envia a data civil da operação no calendário do lojista (`AAAA-MM-DD`, 2000 a 2099). `createdAt` registra em UTC quando a API gravou o movimento.
- **Saldo:** abertura = soma líquida dos dias anteriores já projetados; fechamento = abertura + créditos do dia - débitos do dia. A base começa em zero. Dia sem movimento carrega o saldo anterior. Lançamento retroativo afeta o dia informado e os saldos posteriores assim que é projetado.
- **Histórico:** os lançamentos são imutáveis. A projeção é eventual; `lastProjectedAt` é a atualização mais recente entre os dias projetados até a data consultada. A completude exige conciliação; `null` indica ausência de registros projetados até essa data.

## Não funcionais

| ID | Requisito refinado | Métrica e critério |
|---|---|---|
| RNF-01 | Lançamentos continua disponível se o Consolidado cair. | Derrubar o processo do Consolidado; Lançamentos fica pronto e aceita as requisições válidas do cenário. Após o retorno, o saldo reflete cada registro aceito uma vez. O cenário pressupõe o banco de Lançamentos disponível. |
| RNF-02 | No pico, o Consolidado recebe 50 requisições/s com perda máxima de 5%. | Enviar consultas a 50/s (1.000 em 20 s por padrão; 3.000 em 60 s na validação estendida), com 5 registros/s em paralelo. Medir o p95 e dividir o total de erros HTTP, saldos incorretos, falhas de transporte e timeouts de 2 s pelo total de consultas. A janela, a carga de escrita e o timeout são premissas do ensaio. O limite de 5% vale para consultas; os lançamentos aceitos precisam convergir no saldo. |
| RNF-03 | Segurança e isolamento entre lojistas, incluindo a integração interna. | JWT assinado: assinatura, emissor, audiência, prazo e tipo válidos. Escopo e vínculo ao lojista em cada operação; token ausente/inválido retorna 401 e acesso fora do escopo retorna 403. Na rede de eventos, o relay usa mTLS com CA e identidade de cliente dedicadas; somente a porta interna aceita o evento. No alvo, gateway e APIs aplicam os controles com Cognito, ALB e menor privilégio. |
| RNF-04 | Observabilidade e tratamento de falhas. | Prontidão por serviço, logs estruturados, duração e contagem de requisições. Atraso e itens pendentes na outbox devem ficar observáveis para detectar recuperação incompleta. |

## Contratos HTTP

| Método e caminho | Entrada | Retorno |
|---|---|---|
| `POST /v1/merchants/:merchantId/entries` · porta 8081 | JWT de acesso do lojista, `Idempotency-Key` UUID, JSON com `businessDate`, `direction` (`CREDIT` ou `DEBIT`) e `amountMinor` (string de 1 a 15 dígitos, positiva, sem zeros à esquerda). | 201 novo ou 200 replay, com `id`, `merchantId`, `businessDate`, `direction`, `amountMinor`, `currency` e `createdAt`. Replay inclui `Idempotent-Replay: true`. |
| `GET /v1/merchants/:merchantId/entries?date=AAAA-MM-DD` · porta 8081 | JWT de acesso. Opcional: `limit` (1 a 100; padrão 25) e `after` (cursor UUID da resposta anterior). | 200, `{items, nextAfter}`, em ordem de identificador. Escritas concorrentes podem alterar o conjunto entre páginas. |
| `GET /v1/merchants/:merchantId/daily-balances/:date` · porta 8082 | JWT de acesso e data no caminho. | 200, `merchantId`, `businessDate`, `currency`, `consistency` (`EVENTUAL`), `creditsMinor`, `debitsMinor`, `netMinor`, `openingBalanceMinor`, `closingBalanceMinor`, `entryCount` (string), `lastProjectedAt` (UTC ou `null`). |

Erros retornam `{code, message, requestId}`: 400 para entrada inválida; 401 para credencial ausente/inválida; 403 para escopo de lojista incorreto; 409 para conflito de chave; 413 para corpo acima do limite; 415 para tipo de conteúdo ou codificação incompatível; 503 para falha temporária de armazenamento detectada. Em falha ambígua no POST, repita com a **mesma** chave e os mesmos dados.

**Contrato interno v1.** O relay envia `POST /internal/v1/entries` com `eventId` (ID do lançamento), `merchantId`, `businessDate`, `direction`, `amountMinor` e `version: 1`. O Consolidado responde 204 após o commit ou se aquele identificador já foi processado com o mesmo conteúdo. Retorna 409 quando o mesmo ID está associado a outro lojista, data, direção ou valor. O relay autentica com certificado cliente na integração HTTPS mTLS. A API pública exige escopo `entries:write`, `entries:read` ou `balances:read` conforme a rota.
