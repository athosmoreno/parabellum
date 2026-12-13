# Parabellum

Gerenciador financeiro pessoal, self-hosted e de usuário único. O Parabellum importa dados bancários do **Meu Pluggy** para um banco **PostgreSQL** e oferece uma CLI para sincronização e consulta de status.

O serviço é desenvolvido em **.NET 10** como worker e CLI no mesmo executável. Não há painel web próprio. Os dados ficam no banco configurado por você.

## O que funciona hoje

- Importação de contas, cartões, faturas e transações do Meu Pluggy.
- Sincronização manual e agendada, com deduplicação e atualização de transações pendentes.
- PostgreSQL com migrações do Entity Framework Core, views de consulta e RLS restritiva para os papéis públicos `anon` e `authenticated`.
- CLI para sincronizar, consultar status, validar configuração e aplicar migrações.
- Logs JSON com mascaramento de dados sensíveis; exportação OTLP opcional.
- Imagem Docker executada como usuário não-root.

Integrações com Notion e Telegram, regras de categorização, relatórios e backups automatizados ainda não estão disponíveis.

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
docker compose exec worker dotnet Parabellum.Host.dll status
```

Para encerrar o serviço:

```bash
docker compose down
```

## Desenvolvimento e testes

Requisitos: **.NET 10 SDK**. Para restaurar, compilar e executar os testes:

```bash
dotnet restore Parabellum.slnx
dotnet build Parabellum.slnx --configuration Release --no-restore
dotnet test Parabellum.slnx --configuration Release --no-build
```

Os testes não precisam de credenciais bancárias. Um teste adicional valida migrações e RLS em PostgreSQL 16: usa Docker se estiver disponível ou a connection string definida em `PARABELLUM_TEST_POSTGRES_CONNECTION_STRING`.

O GitHub Actions executa build e testes em pushes e pull requests para `main`.

## Observabilidade opcional

O worker escreve logs JSON no `stdout`. Para iniciar também o OpenObserve local:

```bash
docker compose --profile observability up -d
```

O OpenObserve é publicado apenas em `127.0.0.1:5080`. Configure credenciais próprias no `.env` antes de habilitá-lo e não exponha essa porta publicamente.

## Segurança e privacidade

- Use o Parabellum apenas com contas e dados que você está autorizado a acessar.
- Nunca versione credenciais, connection strings ou arquivos `.env`.
- A chave principal do banco permite acesso aos dados financeiros: mantenha-a somente no ambiente do servidor.
- O RLS restritivo para `anon` e `authenticated` não substitui a proteção das credenciais usadas pelo worker.

## Arquitetura

As decisões arquiteturais estão documentadas em [`docs/adr/`](./docs/adr/). A configuração de exemplo está em [`.env.example`](./.env.example).
