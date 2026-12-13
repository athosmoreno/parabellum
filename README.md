# Parabellum

Gerenciador financeiro pessoal, self-hosted e de usuário único. O Parabellum importa dados bancários do **Meu Pluggy** para um banco **PostgreSQL** e oferece uma CLI para sincronização e consulta de status.

O serviço é desenvolvido em **.NET 10** como worker e CLI no mesmo executável. Não há painel web próprio. Os dados ficam no banco configurado por você.

## O que funciona hoje

- Importação de contas, cartões, faturas e transações do Meu Pluggy, com watermark de histórico inicial por conta e detecção explícita de paginação truncada.
- Sincronização manual, agendada e de catch-up na subida, com lock distribuído (`pg_try_advisory_lock`), contexto EF Core isolado por item, deduplicação e expiração de pendências.
- PostgreSQL com migrações do Entity Framework Core, views com `security_invoker=true` / `security_barrier=true`, RLS restritiva para `anon`/`authenticated` e papel dedicado de menor privilégio `parabellum_worker` (`NOBYPASSRLS`).
- Validação de configuração fail-fast na subida (`IValidateOptions<T>` + `ValidateOnStart`).
- Backup lógico comprimido e criptografado (`pg_dump` + `gzip` + `age` ou `gpg`) via comando `backup`.
- CLI para sincronizar, consultar status, validar configuração, aplicar migrações e gerar backups.
- Logs JSON com mascaramento de dados sensíveis e traces `Parabellum`, `HttpClient` e `Npgsql`; exportação OTLP opcional.
- Imagem Docker não-root com `cap_drop: [ALL]`, `read_only: true` e `healthcheck` por heartbeat.

Integrações com Notion e Telegram, regras de categorização (`config/rules.yaml`) e relatórios diários ainda não estão disponíveis (previstos para fases seguintes).

## Começar com Docker

Você vai precisar de:

- Docker com Docker Compose v2.
- Uma conta e uma aplicação configuradas no [Meu Pluggy](https://meu.pluggy.ai) e no [Dashboard da Pluggy](https://dashboard.pluggy.ai).
- Um banco PostgreSQL. O projeto pode usar Supabase ou uma instância PostgreSQL própria.

### 1. Prepare as credenciais da Pluggy

Conecte suas instituições financeiras pelo Meu Pluggy, crie uma aplicação no Dashboard e obtenha o `Client ID` e o `Client Secret`. Copie também o `itemId` de cada conexão. O uso pessoal do Meu Pluggy pode ter limites de conexões; confira as regras atuais da Pluggy.

### 2. Configure o ambiente

Crie o arquivo `.env` a partir do exemplo:

```powershell
Copy-Item .env.example .env
```

No macOS ou Linux:

```bash
cp .env.example .env
chmod 600 .env
```

Edite `.env` e substitua os valores de exemplo:

- `Database__ConnectionString`: connection string de **runtime** usando o papel de menor privilégio `parabellum_worker` (somente DML, `NOBYPASSRLS`, `SSL Mode=Require`). No Supabase, prefira o **Session Pooler**.
- `Database__DirectConnectionString`: connection string direta com usuário owner (`postgres`) usada apenas para `db migrate` e `backup` (`SSL Mode=Require`).
- `Database__AutoMigrateOnStartup`: mantenha `false` em produção e aplique migrações explicitamente via `db migrate`.
- `Pluggy__ClientId` e `Pluggy__ClientSecret`: credenciais da aplicação Pluggy.
- `Pluggy__ItemIdsCsv`: `itemId`s separados por vírgula.

Não compartilhe nem versione o `.env`. As opções de agendamento e telemetria também podem ser ajustadas nesse arquivo.

### 3. Aplique as migrações e configure o papel `parabellum_worker`

1. Aplique as migrações usando a connection string owner (`Database__DirectConnectionString`):

```bash
docker compose run --rm worker db migrate
```

2. Na primeira instalação, habilite o login e defina uma senha forte para o papel `parabellum_worker` (que a migração cria com `NOBYPASSRLS`, permissões apenas de DML e políticas RLS dedicadas):

```sql
ALTER ROLE parabellum_worker WITH LOGIN PASSWORD 'TROQUE_POR_SENHA_FORTE' NOBYPASSRLS;
```

3. Use `parabellum_worker` em `Database__ConnectionString` (no Supabase Session Pooler, o usuário tem o formato `parabellum_worker.<PROJECT_REF>`).

### 4. Inicie o serviço e faça a primeira sincronização

```bash
docker compose up -d --build
docker compose exec worker dotnet Parabellum.Host.dll config validate
docker compose exec worker dotnet Parabellum.Host.dll sync --full
docker compose exec worker dotnet Parabellum.Host.dll status
```

`sync --full` importa o histórico disponível. Para sincronizações seguintes, use `sync` sem a opção `--full`. O worker também executa sincronizações conforme o cron configurado; isso não força a atualização dos dados no banco, que depende da Pluggy e das instituições financeiras.

## Comandos

Os comandos administrativos são executados dentro do container:

```bash
docker compose exec worker dotnet Parabellum.Host.dll config show
docker compose exec worker dotnet Parabellum.Host.dll config validate
docker compose exec worker dotnet Parabellum.Host.dll db migrate
docker compose exec worker dotnet Parabellum.Host.dll sync
docker compose exec worker dotnet Parabellum.Host.dll sync --full
docker compose exec worker dotnet Parabellum.Host.dll sync --no-migrate
docker compose exec worker dotnet Parabellum.Host.dll status
docker compose exec worker dotnet Parabellum.Host.dll backup
```

Códigos de saída da CLI: `0` sucesso, `1` falha em execução, `2` argumentos/configuração inválidos, `3` lock de sincronização ocupado, `4` sincronização concluída como `partial`.

## Backup lógico criptografado e restauração

Antes de gerar backups com `age`, gere um par de chaves fora do servidor de produção e configure apenas a chave pública (`Backup__AgePublicKey`) no `.env`:

```bash
age-keygen -o parabellum-backup-key.txt
```

Para gerar o backup comprimido e criptografado (usa `Database__DirectConnectionString`, ou `Database__ConnectionString` como fallback):

```bash
docker compose exec worker dotnet Parabellum.Host.dll backup
```

Para restaurar em uma instância PostgreSQL limpa e descartável usando a chave privada guardada fora do servidor:

```bash
psql "Host=localhost;Port=5432;Database=postgres;Username=postgres" -c "CREATE ROLE parabellum_worker NOLOGIN NOBYPASSRLS; DROP SCHEMA IF EXISTS public;"
age -d -i parabellum-backup-key.txt parabellum-backup-YYYYMMDD-HHMMSSZ.sql.gz.age | gzip -d | psql -v ON_ERROR_STOP=1 "Host=localhost;Port=5432;Database=postgres;Username=postgres"
```

Para encerrar o serviço:

```bash
docker compose down
```

## Desenvolvimento e testes

Requisitos: **.NET 10 SDK** (fixado em [`global.json`](./global.json)). Para restaurar, compilar e executar os testes:

```bash
dotnet restore Parabellum.slnx
dotnet build Parabellum.slnx --configuration Release --no-restore
dotnet test Parabellum.slnx --configuration Release --no-build
```

Os testes não precisam de credenciais bancárias. Os testes de integração com PostgreSQL 16 (RLS, `security_invoker`, papel `parabellum_worker`, `pg_try_advisory_lock` e backup/restauração) usam `[PostgresFact]`: localmente exigem Docker ativo ou `PARABELLUM_TEST_POSTGRES_CONNECTION_STRING` (com skip explícito se ausentes), e no CI (`CI=true` / `PARABELLUM_REQUIRE_POSTGRES_TESTS=true`) são obrigatórios.

O GitHub Actions executa auditoria de pacotes (`dotnet list package --vulnerable --include-transitive`), build, testes unitários e de integração com PostgreSQL real, e build multi-arquitetura Docker (`linux/amd64`, `linux/arm64`) em pushes e pull requests para `main`.

## Observabilidade opcional

O worker escreve logs JSON no `stdout`. Defina `OPENOBSERVE_ROOT_PASSWORD` com uma senha forte no `.env` (o Docker Compose valida essa variável na leitura do `docker-compose.yml` e falha se estiver vazia). Para iniciar também o OpenObserve local:

```bash
docker compose --profile observability up -d
```

O OpenObserve usa versão e digest pinados, container `read_only`, `cap_drop: [ALL]` e é publicado apenas em `127.0.0.1:5080`. Nunca exponha essa porta publicamente.

## Segurança e privacidade

- Use o Parabellum apenas com contas e dados que você está autorizado a acessar.
- Nunca versione credenciais, connection strings ou arquivos `.env`.
- A chave principal do banco permite acesso aos dados financeiros: mantenha-a somente no ambiente do servidor.
- O RLS restritivo para `anon` e `authenticated` não substitui a proteção das credenciais usadas pelo worker.

## Arquitetura

As decisões arquiteturais estão documentadas em [`docs/adr/`](./docs/adr/). A configuração de exemplo está em [`.env.example`](./.env.example).
