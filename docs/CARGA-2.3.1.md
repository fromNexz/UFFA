# Carga de dados pelo agente — 2.3.1

A 2.3.0 acrescenta ao agente a capacidade **`carga`**: o proprio agente replica a tabela do master no PDV, sob demanda do Lovable, sem passar pelo `monitor.exe`. O monitor continua intacto e continua fazendo o ciclo dele. A 2.3.1 corrige a verificacao de conteudo entre servidores com encodings diferentes (ver `O que mudou na 2.3.1`).

O canal ja existia (`admin/commands` -> `agent-pull-config` -> execucao no servidor -> `agent-action-result`). O que a 2.3.0 acrescenta e um alvo novo, `carga`, com validacao local e SQL montado pelo agente.

## O que mudou na 2.3.1

- Hash canonico em bytes UTF-8. Antes o `md5` era calculado sobre os bytes do encoding de cada servidor: o master e WIN1252 e o PDV e UTF8, e os mesmos caracteres geravam hashes diferentes. Uma carga aplicada corretamente era reportada como `ERRO`.
- Sessao do hash com `timezone`, `datestyle`, `extra_float_digits` e `bytea_output` fixados, para que `timestamptz::text`, `float::text` e `bytea::text` sejam iguais nos dois lados.
- Nenhuma mudanca no pedido, no relatorio ou na allowlist: quem ja chama a 2.3.0 nao precisa alterar nada.

## Ativo novo: `carga`

```
{ "id": "carga", "kind": "process", "allowed_operations": ["start"], "allow_force": false,
  "tables": [ ... tabelas liberadas nesta loja ... ],
  "pdvs":   [ ... PDV liberados nesta loja ... ] }
```

O agente anuncia esse alvo sozinho no heartbeat — nao depende do `agent.json` da loja. As listas `tables` e `pdvs` vem do `config\carga.json` do servidor, entao o painel descobre o que a loja aceita sem configuracao duplicada no Lovable.

## Ligar a carga na loja

Crie `C:\infra-monitor-unificado\config\carga.json`:

```json
{
  "enabled": true,
  "tabelas": ["erro_db"],
  "pdvs": ["192.168.1.251", "192.168.1.252"],
  "psql": "C:\\CISS\\PostgreSQL\\9.1\\bin\\psql.exe",
  "pgpass": "",
  "master_host": "localhost",
  "master_port": 5432,
  "master_database": "frcaixa_server",
  "master_user": "postgres",
  "pdv_database": "frcaixa",
  "work_dir": "C:\\FrCaixaMonitor\\carga",
  "timeout_seconds": 240
}
```

Regras:

- `enabled=false` (padrao) ou arquivo ausente: nenhuma carga e aceita. Falha fechada.
- `tabelas` vazia: nenhuma carga e aceita.
- `pgpass` e o arquivo de credenciais do PostgreSQL lido pelo agente. Vazio quando o `pg_hba` confia na origem; nesse caso apague a chave. Se o servidor exigir senha, aponte para o caminho do perfil da conta que roda o servico — sem ele o `psql` falha e a carga retorna `PENDENTE`.
- `work_dir` precisa existir. Crie `C:\FrCaixaMonitor\carga` antes de liberar a carga.
- Depois de editar, reinicie o servico `InfraMonitorAgent`. O proximo heartbeat anuncia a nova allowlist.

### Disparo local, para o piloto

O mesmo caminho de codigo do Lovable, disparado na propria loja:

```
C:\infra-monitor-unificado\bin\InfraMonitor.Agent.exe --carga "{\"tabela\":\"erro_db\",\"pdv\":\"192.168.1.251\"}"
```

O executavel descobre sozinho a raiz do agente (a pasta pai de `bin`). A saida e o mesmo relatorio `STATUS=...` do caminho remoto, e a allowlist local vale igual: tabela e PDV fora da lista sao recusados antes de tocar em qualquer banco. Nao usa fila, nao usa token e nao amplia a superficie remota — existe para validar a carga antes de o painel estar ligado.

### Tabela do piloto

`erro_db` foi escolhida por quatro motivos, todos verificados na loja:

1. Quando o piloto rodou, o master tinha 4 linhas e os dois PDV tinham 0 — a mudanca e visivel antes e depois.
2. A estrutura e identica nos tres: `idempresa integer, idcaixa integer, idplanilha integer, dtcaixa timestamptz, sqldbcode integer, sqlerrtext varchar(5000), dterro timestamptz`.
3. Nao esta no ciclo do monitor (o `controle_cadastro` nao a lista) e nao aparece em nenhum executavel — logo o monitor nao refaz a carga e o piloto nao disputa a `_temp` com ele.
4. E tabela de diagnostico: o conteudo nao tem efeito de negocio, mesmo que o PDV volte a escrever nela depois.

## Pedido feito pelo Lovable

Rota ja existente, sem mudanca de backend:

```
POST <api>/admin/commands
Authorization: Bearer <JWT de administrador>
Content-Type: application/json

{
  "host_id": "<uuid da loja>",
  "target_id": "carga",
  "operation": "start",
  "reason": "{\"tabela\":\"erro_db\",\"pdv\":\"192.168.1.251\",\"modo\":\"substituir\"}"
}
```

- `reason` e **texto**, nao objeto. O campo pode ter de 3 a 500 caracteres para alvos que nao sejam `powershell`/`cmd`.
- `tabela`: nome minusculo, `[a-z][a-z0-9_]*`. Tem de estar na allowlist local, senao o agente recusa.
- `pdv`: opcional. Se omitido, a carga roda em todos os PDV da allowlist. Precisa ser um IPv4 literal e estar na allowlist.
- `modo`: `substituir` (padrao). A 2.3.1 so implementa esse modo.
- Campos desconhecidos sao ignorados. **Nao existe caminho para mandar SQL**: o agente monta o SQL a partir do nome validado da tabela.

O painel novo tem um formulario que faz exatamente essa chamada e mostra o resultado sem recarregar a pagina.

## Situacao: Concluido / Pendente / Erro

O comando guarda `status` (`pending`, `dispatched`, `done`, `expired`), `result` (`ok`, `error`) e `message`. O agente devolve a situacao no **primeiro campo** da mensagem:

```
STATUS=CONCLUIDO
TABELA=status_spc
MODO=substituir
PDVS=192.168.1.251,192.168.1.252
TEMPO_S=3.84
[PDV 192.168.1.251] LINHAS_MASTER=1 LINHAS_ANTES=0 LINHAS_DEPOIS=1 HASH_MATCH=SIM TEMPO_S=1.72
[PDV 192.168.1.252] LINHAS_MASTER=1 LINHAS_ANTES=0 LINHAS_DEPOIS=1 HASH_MATCH=SIM TEMPO_S=1.90
```

O painel deriva o selo a partir disso:

| Situacao no painel | Quando |
|---|---|
| **Concluido** | `STATUS=CONCLUIDO` na mensagem e `result=ok` |
| **Pendente** | comando ainda `pending`/`dispatched`, ou `STATUS=PENDENTE` (falha reexecutavel: PDV fora do ar, lock timeout, statement timeout) |
| **Erro** | `result=error`, ou `STATUS=ERRO`, ou comando `expired` |

`PENDENTE` e reexecutavel: a mesma chamada de novo repete a carga. `ERRO` nao e reexecutavel sem mudanca de estado.

## O que o agente faz, passo a passo

1. Valida `reason`, a tabela contra a allowlist local e o PDV contra a allowlist local. Recusa antes de tocar em qualquer banco.
2. Le no master a lista de colunas e tipos (`information_schema.columns`) e o hash do conteudo atual.
3. Exporta a tabela do master para CSV com `\copy` (cliente, sem exigir superusuario no servidor) em `work_dir`.
4. No PDV, garante que a tabela e a `<tabela>_temp` existam com a mesma estrutura (so cria se nao existirem).
5. Carrega a `_temp` com `\copy` e aplica em **uma transacao**: `TRUNCATE` + `INSERT ... SELECT` da temp. Se qualquer passo falhar, a transao inteira e revertida e o PDV fica como estava.
6. Recalcula o hash no PDV e compara com o do master. Divergencia e `ERRO`.
7. Limpa o CSV e o script gerados.

O hash e `md5(string_agg(h, '' ORDER BY h))` sobre `h = md5(convert_to(concat_ws(chr(31), colunas...), 'UTF8'))`, com as colunas nomeadas e nao sobre `t::text`. Assim a comparacao independe da ordem fisica das colunas e do encoding de cada servidor: o master e WIN1252 e o PDV e UTF8, e `md5(texto)` daria valores diferentes para os mesmos caracteres. A sessao do hash fixa `timezone=UTC`, `datestyle=ISO`, `extra_float_digits=3` e `bytea_output=hex`.

## Limites conhecidos

- **PostgreSQL 9.1.** `to_regclass` nao existe nessa versao; a existencia e lida de `pg_class`. `CREATE TABLE ... LIKE` tambem nao existe: a tabela e criada com `CREATE TABLE` montado a partir do `information_schema` do master.
- **Um comando ativo por loja.** O indice unico `im_one_active_command` aceita uma carga por vez. A segunda carga da mesma loja e recusada com HTTP 409.
- **Prazo de 10 minutos.** `im_queue` expira o comando em 10 minutos. A carga leva segundos; o resultado tardio ainda e registrado, mas o comando fica `expired`.
- **O dado vem do master.** A 2.3.1 replica master -> PDV. Para o Lovable escrever dados novos no master, ainda falta o transporte do payload (ver abaixo).
- **Colisao com o monitor.** Se a tabela tambem esta no ciclo do monitor, os dois replicam a mesma origem e convergem para o mesmo conteudo. Para o piloto isso nao atrapalha, porque a tabela escolhida nao e lida por nenhum executavel do ERP/PDV.
- **Sem lock cruzado.** O monitor nao usa advisory lock; se ele estiver no meio de uma carga da mesma tabela, os dois podem disputar a `_temp`. O piloto usa tabela sem uso no ERP/PDV por esse motivo.

## O que falta para producao

1. **Transporte do payload.** O Lovable precisa entregar as linhas novas ate o master. A rota atual aceita ate 500 caracteres no `reason`; dados de volume real exigem uma rota nova no backend (tabela de cargas no Supabase + `agent-cargas` + `agent-carga-result`) ou o transporte pela propria tabela do master, com o Lovable escrevendo la por um caminho ja existente. Isso exige acesso ao projeto Supabase: aplicar migration e publicar a Edge Function.
2. **Alinhamento de `controle_cadastro`.** O agente ainda nao escreve `dtatualizacao` no PDV. Sem isso o monitor pode refazer a mesma tabela no ciclo seguinte. O conteudo fica igual, mas o trabalho e repetido.
3. **Gatekeeper do restart.** O agente ainda nao segura o restart horario do monitor durante uma carga. Ver a discussao do formato 1.

## Atualizacao da loja

Execute `maintenance/COMANDO-ATUALIZAR-2.3.1.txt` em PowerShell como administrador. UUID, token, catalogo existente e diario sao preservados. Depois de atualizar:

1. Crie `C:\FrCaixaMonitor\carga`.
2. Crie `C:\infra-monitor-unificado\config\carga.json` (modelo em `agent/config/carga.example.json`).
3. Reinicie o servico `InfraMonitorAgent`.
4. Confira no painel que o alvo `carga` aparece com a tabela e os PDV da loja.
5. Rode o piloto com `--carga` (local) ou pelo painel (Lovable).

### O que a carga **nao** faz

- Nao escreve no master. O master e a origem; o agente so le de la e escreve no PDV.
- Nao apaga tabela de negocio: o alvo so existe para as tabelas da allowlist local, e o piloto usa uma tabela de diagnostico.
- Nao substitui o ciclo do monitor. As duas maquinas replicam a mesma origem e convergem para o mesmo conteudo.
