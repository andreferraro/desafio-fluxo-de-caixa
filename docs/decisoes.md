# Decisões arquiteturais

## ADR-01 · Lançamentos e Consolidado independentes

**Contexto.** O registro precisa continuar se o Consolidado cair (RNF-01). Se houver uma falha após o commit, o movimento ainda precisa chegar ao saldo.

**Decisão.** Lançamentos confirma o movimento e o item da outbox na mesma transação. Um relay entrega o evento depois. O Consolidado aplica cada ID uma vez, com inbox e totais na mesma transação. Cada serviço acessa seu próprio banco.

**Alternativas.** Uma chamada síncrona é mais simples, mas deixa o registro exposto à indisponibilidade do Consolidado. Um broker facilita a distribuição para vários consumidores, mas ainda exige ligar a publicação ao commit. Neste fluxo, um relay atende a um único consumidor.

**Consequência.** O saldo pode atrasar. A operação acompanha a idade da outbox e verifica a convergência após uma queda. Os testes exercitam a indisponibilidade e a perda de confirmação.

## ADR-02 · C#, ASP.NET Core e PostgreSQL

**Contexto.** O desafio tem poucas rotas e exige operações monetárias exatas, idempotência sob concorrência e testes locais reproduzíveis.

**Decisão.** C# no .NET 10 LTS, APIs mínimas do ASP.NET Core e SQL parametrizado com Npgsql. PostgreSQL garante atomicidade e unicidade. A API representa centavos como strings; o banco usa `bigint` para valores individuais e `numeric` para totais.

**Alternativas.** Controllers e ORM são opções para uma API maior. Aqui, as rotas cabem em APIs mínimas e o SQL direto deixa visíveis a transação, a chave única e a reserva dos eventos.

**Consequência.** A equipe mantém o schema e as consultas diretamente. Os testes com PostgreSQL conferem o efeito das transações e a precisão dos totais.

## ADR-03 · Projeção diária e saldo acumulado na leitura

**Contexto.** O lojista consulta o saldo de uma data (RF-03), inclusive em dias sem movimento. Créditos e débitos retroativos podem chegar depois que outros dias já foram projetados.

**Decisão.** O Consolidado guarda créditos, débitos e contagem por lojista e dia. A consulta calcula a abertura a partir dos dias anteriores e o fechamento com o movimento do dia.

**Alternativas.** Somar os lançamentos brutos em cada consulta aumenta a leitura. Gravar o saldo de fechamento de cada dia acelera a consulta, mas exige corrigir todos os dias seguintes após um lançamento retroativo.

**Consequência.** Um movimento retroativo atualiza uma linha. O custo da consulta cresce com a quantidade de dias, por isso o teste usa histórico e valida o saldo exato a 50 consultas por segundo (RNF-02).

## ADR-04 · Segurança corporativa no alvo, execução local isolada

**Contexto.** A arquitetura precisa separar o acesso do lojista da entrega interna de eventos (RNF-03). A execução local precisa ser reproduzível em uma máquina de avaliação.

**Decisão.** No alvo, o gateway valida acesso público com OAuth2/JWT; as APIs conferem o vínculo com o lojista e o listener privado verifica o certificado do relay por mTLS. Localmente, o Compose usa portas restritas à máquina e credenciais de demonstração.

**Alternativas.** Concentrar a autorização no gateway levaria para a borda a regra que vincula o usuário ao lojista. Reproduzir toda a infraestrutura corporativa na execução local exigiria credenciais e serviços externos para testar a regra de caixa.

**Consequência.** O teste local verifica isolamento, contratos e recuperação da aplicação. Valide JWT, mTLS e falha de zona em um ambiente equivalente ao de produção.
