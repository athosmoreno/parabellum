# Parabellum — Gerenciador Financeiro Pessoal (Pluggy + Supabase + Notion + Telegram)

Gerenciador financeiro pessoal *self-hosted*, de usuário único e foco em privacidade, construído em **.NET 10 LTS** (Worker Service + CLI administrativa no mesmo binário).

- **Fonte de dados bancários:** [Meu Pluggy](https://meu.pluggy.ai) (uso pessoal via Open Finance).
- **Fonte de verdade:** **Supabase Postgres** (`sa-east-1`, São Paulo) com schema PostgreSQL padrão em `snake_case`, views SQL de baixo *egress* e **Row Level Security (RLS)** em modo *deny-all* para `anon` e `authenticated`.
- **Interface visual (Fase 2):** **Notion** (*Data Sources API `2025-09-03`+*), sem painel web próprio.
- **Consultas rápidas e alertas (Fase 3):** **Bot privado no Telegram** com resumo diário às 21h00 (`America/Sao_Paulo`).
- **Observabilidade:** **OpenTelemetry** nativo (logs JSON com mascaramento de PII no `stdout` + exportação OTLP opcional para **OpenObserve** local).

---

## Status das Fases de Entrega

- [x] **Fase 1 — Fundação:** ADRs iniciais, solution .NET 10, Docker multi-arch (`amd64`/`arm64`) não-root, schema EF Core + migrações + views SQL + RLS *deny-all*, cliente HTTP Meu Pluggy (`/auth` com cache/renovação em `401`, `/items/{id}`, `/accounts`, `/bills` e `/v2/transactions` com paginação por cursor), deduplicação idempotente em 2 níveis, pareamento básico de transferências internas, CLI (`db migrate`, `sync`, `sync --full`, `status`, `config`) e suíte de testes offline com fixtures.
- [ ] **Fase 2 — Notion:** `notion setup`, sincronização incremental com rate limit (3 req/s + `Retry-After`), proteção de categorias editadas manualmente no Notion e guia das views sugeridas.
- [ ] **Fase 3 — Telegram:** bot com *allowlist* de `chat_id`, `/hoje`, `/ontem`, `/cartao` (botões inline), `/faturas`, `/mes`, `/categoria`, `/saldo`, `/sync`, `/status`, `/config` e resumo diário agendado às 21h00.
- [ ] **Fase 4 — Inteligência:** motor de regras em `config/rules.yaml` com `--dry-run`, agrupamento/projeção de parcelamentos, detecção de assinaturas recorrentes e cálculo de ritmo de gastos do mês.
- [ ] **Fase 5 — Robustez:** alertas proativos de expiração de consentimento/erros/cota do banco, exportação periódica de backup lógico para fora do Supabase com verificação de restauração e receptor opcional de webhook (`X-Pluggy-Signature`).

As decisões arquiteturais detalhadas estão registradas em [`docs/adr/`](./docs/adr/).

---

## Restrições Importantes do Meu Pluggy (Uso Pessoal)

O Parabellum foi projetado especificamente para as regras do caminho gratuito de uso pessoal da Pluggy:

1. **Uso exclusivamente pessoal (mesmo CPF):** gratuito para até **5 conexões ativas**, todas do mesmo titular. Não suporta uso comercial nem contas de terceiros.
2. **Conexão via conector `MeuPluggy`:** os bancos são autorizados via Open Finance em [meu.pluggy.ai](https://meu.pluggy.ai). No [Dashboard da Pluggy](https://dashboard.pluggy.ai), você cria sua aplicação e vincula o conector **MeuPluggy** (e não o conector direto da instituição); cada instituição conectada gera um **Item** (`itemId`).
3. **Sem listagem automática de itens (`GET /v2/items` indisponível):** contas de uso pessoal não expõem `GET /v2/items`. Copie os `itemId`s manualmente no Dashboard da Pluggy e informe-os em `Pluggy__ItemIdsCsv` no `.env` (máximo de 5 IDs separados por vírgula).
4. **Atualização automática a cada 24 horas:** a sincronização bancária ocorre automaticamente uma vez por dia nos servidores da Pluggy e **não pode ser forçada manualmente** via API. Por isso, todo relatório do sistema exibe explicitamente a data/hora da última atualização reportada pela Pluggy (`lastUpdatedAt`).
5. **Validade do consentimento (`consentExpiresAt`):** a autorização dura **1 ano** (dependendo das regras vigentes do Open Finance). O comando `status` (e os alertas do Telegram na Fase 3/5) monitora os dias restantes até a expiração.

---

## Passo a Passo de Configuração

### 1. Obter Credenciais no Meu Pluggy

1. Crie sua conta em [meu.pluggy.ai](https://meu.pluggy.ai) e conecte suas instituições financeiras (até 5).
2. Acesse [dashboard.pluggy.ai](https://dashboard.pluggy.ai) com o mesmo e-mail e crie uma nova aplicação.
3. Copie o **`Client ID`** e o **`Client Secret`** da aplicação (guarde apenas no `.env` do servidor).
4. Conecte seus bancos na aplicação através do conector **MeuPluggy** e anote o UUID (`itemId`) de cada conexão criada.

### 2. Criar e Configurar o Projeto no Supabase (`sa-east-1`)

1. No [Supabase Dashboard](https://supabase.com/dashboard), crie um novo projeto na região **`South America (São Paulo) — sa-east-1`** (plano Free).
2. **Desative cadastros públicos no Auth:** vá em *Authentication → Providers / User Signups* e desmarque **Allow new users to sign up** (o sistema é de usuário único e sem interface web).
3. **Copie as Connection Strings Postgres:** clique em **Connect** no topo do painel:
   - **Supavisor Session Pooler (porta `5432`)** → coloque em `Database__ConnectionString` no `.env`. Compatível com redes IPv4/IPv6 e ideal para um único processo Worker persistente. *(Se optar pelo Transaction Pooler na porta `6543`, adicione `;No Reset On Close=true;Max Auto Prepare=0` à string).*
   - **Direct Connection** *(opcional, se seu servidor tiver IPv6)* → coloque em `Database__DirectConnectionString` para execução de migrações e backups; se deixada em branco, o sistema usa `Database__ConnectionString`.
4. **Onde fica cada chave do Supabase:**
   - `sb_publishable_...` (sucessora da `anon`): chave pública sujeita a RLS. Como todas as tabelas financeiras têm **RLS ativada sem nenhuma policy permissiva** e privilégios revogados para `anon` e `authenticated`, essa chave **não consegue ler nem escrever nada**.
   - `sb_secret_...` (sucessora da `service_role`): ignora RLS. Só será usada no servidor do worker caso você ative upload de backups para um bucket privado do Supabase Storage na Fase 5 — **jamais** exponha em repositório, Notion, Telegram ou frontend.
   - **Supabase Vault:** reservado exclusivamente para segredos que precisem ser lidos *dentro do banco Postgres* (ex.: chamadas `pg_net`). Os segredos do worker (`Pluggy`, `Notion`, `Telegram`) ficam apenas no `.env` do servidor Docker.

### 3. Configurar o `.env` e Subir com Docker Compose

```bash
cp .env.example .env
chmod 600 .env
# Edite o arquivo .env com suas connection strings, ClientId/ClientSecret e ItemIdsCsv
```

Suba o worker (imagem multi-arch `x86_64` / `ARM64`, rodando como usuário não-root e filesystem raiz somente leitura):

```bash
docker compose up -d --build
```

Para subir também o backend open-source de observabilidade **OpenObserve** (acessível **somente** em `127.0.0.1:5080` para acesso via Tailscale ou túnel SSH `ssh -L 5080:127.0.0.1:5080 usuario@servidor`, com retenção automática de 30 dias):

```bash
docker compose --profile observability up -d --build
```

---

## Comandos da CLI Administrativa

Todos os comandos administrativos rodam usando o mesmo executável dentro do container:

```bash
# Validar variáveis de ambiente e limites do Meu Pluggy
docker compose exec worker dotnet Parabellum.Host.dll config validate

# Visualizar configuração ativa (com segredos e IDs mascarados)
docker compose exec worker dotnet Parabellum.Host.dll config show

# Aplicar migrações EF Core, views SQL e bloqueio RLS no Supabase
docker compose exec worker dotnet Parabellum.Host.dll db migrate

# Primeira importação completa do histórico disponível nas contas
docker compose exec worker dotnet Parabellum.Host.dll sync --full

# Sincronização incremental do dia a dia
docker compose exec worker dotnet Parabellum.Host.dll sync

# Consultar saúde das conexões, validade do consentimento e uso dos 500 MB do Supabase
docker compose exec worker dotnet Parabellum.Host.dll status
```

---

## Como Validar Manualmente a Fase 1

1. **Migração e primeira carga:**
   - Execute `docker compose exec worker dotnet Parabellum.Host.dll db migrate` e depois `sync --full`.
   - Confira que conexões, contas, cartões, faturas e transações foram importados.
2. **Idempotência (zero duplicatas):**
   - Execute `docker compose exec worker dotnet Parabellum.Host.dll sync` uma segunda vez imediatamente em seguida.
   - O relatório deve exibir `Faturas (novas/atual.): 0 / 0` e `Transações (novas/at.): 0 / 0`.
3. **Saúde e monitoramento de cota:**
   - Execute `docker compose exec worker dotnet Parabellum.Host.dll status` e verifique o percentual de uso de `500,00 MB`, a data da última atualização de cada banco na Pluggy e os dias restantes de consentimento.
4. **Verificação explícita de bloqueio RLS com a `sb_publishable_...`:**
   - Teste no terminal que a API pública REST do Supabase nega leitura das tabelas financeiras mesmo com a publishable key válida do projeto:
     ```bash
     curl -i "https://SEU_PROJECT_REF.supabase.co/rest/v1/transactions?select=*" \
       -H "apikey: sb_publishable_SUA_CHAVE_AQUI"
     ```
   - Resultado esperado: `401`/`403` (`permission denied for table transactions`, código `42501`) ou zero registros acessíveis.

---

## Desenvolvimento Local e Testes Automatizados

Requisitos: **.NET 10 SDK (`10.0.100` ou superior)**. Nenhum teste precisa de rede ou credenciais reais (usa fixtures JSON anonimizadas e `HttpMessageHandler` fake; se o Docker estiver ativo na máquina ou `PARABELLUM_TEST_POSTGRES_CONNECTION_STRING` estiver definida, executa também os testes em PostgreSQL 16 real validando views e `SET LOCAL ROLE anon/authenticated`).

```bash
dotnet build Parabellum.slnx -c Release
dotnet test Parabellum.slnx -c Release
```

---

## Limites do Supabase Free e Gatilhos de Upgrade ou Migração

Limites relevantes do plano gratuito monitorados pelo projeto:

| Recurso | Limite Gratuito | Mitigação no Parabellum |
|---|---|---|
| Armazenamento Postgres | **500 MB** | Sem payloads brutos nem logs no banco; rotação automática de `sync_runs` (> 90 dias); monitoramento em `status`. |
| Egress total | **5 GB / mês** | Views SQL agregadas (`v_monthly_cashflow_summary`, `v_monthly_category_spending`, `v_card_current_cycle`, `v_upcoming_bills`). |
| Backups gerenciados | **Não incluído** | Exportação periódica de backup lógico comprimido para fora do Supabase (Fase 5). |
| Inatividade | **Pausa após ~7 dias** | Sincronizações agendadas diárias mantêm atividade natural; falhas por pausa são tratadas como erro recuperável sem derrubar o container. |

**Quando considerar sair do plano gratuito:**
- Uso do banco ultrapassar consistentemente **350–400 MB**;
- Necessidade de Point-in-Time Recovery (PITR) / backups gerenciados pelo provedor;
- Pausas ocorrendo na prática em períodos sem uso.

> **Recomendação de custo:** antes de assinar o plano Supabase Pro (a partir de US\$ 25/mês), avalie subir uma instância PostgreSQL 16 padrão no mesmo VPS/VM privada (ou em um VPS dedicado de baixo custo com backup externo automatizado). Como todo o schema do Parabellum utiliza exclusivamente **PostgreSQL padrão** sem extensões proprietárias nas tabelas de negócio, migrar consiste apenas em apontar `Database__ConnectionString`, rodar `db migrate` e restaurar o backup lógico.
