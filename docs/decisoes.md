# Decisões arquiteturais

## ADR-01 · Lançamentos e Consolidado independentes

**Contexto.** O registro precisa continuar se o Consolidado cair (RNF-01). Se houver uma falha após o commit, o movimento ainda precisa chegar ao saldo.

**Decisão.** Lançamentos confirma o movimento e o item da outbox na mesma transação. Um relay entrega o evento depois. O Consolidado aplica cada ID uma vez, com inbox e totais na mesma transação. Cada serviço acessa seu próprio banco.

**Alternativas.** Uma chamada síncrona é mais simples, mas deixa o registro exposto à indisponibilidade do Consolidado. Um broker facilita a distribuição para vários consumidores, mas ainda exige ligar a publicação ao commit. Neste fluxo, um relay atende a um único consumidor.

**Consequência.** O saldo pode atrasar. A operação acompanha a idade da outbox e verifica a convergência após uma queda. Os testes exercitam a indisponibilidade, a perda de confirmação e o conflito de identidade do evento. A inbox guarda o conteúdo recebido: a repetição idêntica tem efeito único; um ID associado a conteúdo divergente retorna 409.

**Evolução.** Quando houver um segundo consumidor independente ou quando a taxa de chegada e a idade da outbox exigirem outra capacidade de entrega, publique os eventos confirmados em um tópico SNS com uma fila SQS por consumidor. Cada consumidor confirma e deduplica seus eventos separadamente. Preserve o ID e o contrato v1 na migração; primeiro valide o consumidor e sua conciliação, depois altere o destino do relay. Retentativas e isolamento de mensagens com falha serão definidos por consumidor. O relay HTTP atende ao requisito atual de um consumidor.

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

## ADR-04 · JWT e mTLS com identidade local e corporativa

**Contexto.** A arquitetura precisa separar o acesso do lojista da entrega interna de eventos (RNF-03). A execução local precisa ser reproduzível em uma máquina de avaliação.

**Decisão.** No alvo, o gateway valida acesso público com OAuth2/JWT; as APIs conferem o vínculo com o lojista e o listener privado verifica o certificado do relay por mTLS. Na demonstração, a biblioteca JwtBearer valida JWT HS256 assinado por uma chave aleatória local; o Kestrel exige certificado cliente assinado pela CA de demonstração na porta privada. O relay também valida a CA, uso e nome do servidor. No alvo, o Cognito emite JWT RS256 e o ALB verifica mTLS na porta 8443; a tarefa aceita identidade de serviço somente na porta interna, acessível pela rede do ALB.

**Alternativas.** Concentrar a autorização no gateway levaria para a borda a regra que vincula o usuário ao lojista. Reproduzir Cognito, WAF e ALB na máquina local exigiria infraestrutura externa. O mecanismo de JWT e o handshake mTLS são exercitados localmente; o serviço gerenciado exige validação no ambiente AWS.

**Consequência.** O teste local verifica assinatura, claims, escopos, isolamento, handshake mTLS, identidade de serviço, contratos e recuperação. Valide o gateway, certificados, rede e falha de zona no alvo.
