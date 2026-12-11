using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Uffa.InfraMonitor {
// Execucao de carga Format 2: o agente replica master -> PDV sob demanda do Lovable.
// Regra de ouro: nada de SQL arbitrario chega ao banco. O pedido traz apenas identificadores
// validados contra a allowlist local da loja; o SQL e montado pelo agente.
public sealed class CargaFailure : Exception {
    public readonly bool Retryable;
    public CargaFailure(string message, bool retryable) : base(message) { Retryable = retryable; }
}

public sealed class CargaRequest {
    public string Tabela;
    public string Pdv;
    public string Modo;

    static readonly Regex TabelaRegex = new Regex("^[a-z][a-z0-9_]{0,62}$", RegexOptions.CultureInvariant);
    static readonly Regex IpRegex = new Regex("^(25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9][0-9]|[0-9])(\\.(25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9][0-9]|[0-9])){3}$", RegexOptions.CultureInvariant);

    public static CargaRequest Parse(Dictionary<string, object> command) {
        string reason = Json.Str(command, "reason");
        if (reason.Length == 0 || reason.Length > 500) throw new CargaFailure("Pedido de carga invalido: reason deve ter entre 1 e 500 caracteres.", false);
        Dictionary<string, object> body;
        try { body = Json.Obj(Json.Parse(reason)); }
        catch { throw new CargaFailure("Pedido de carga invalido: reason deve ser um objeto JSON.", false); }
        var r = new CargaRequest();
        r.Tabela = Json.Str(body, "tabela", "").Trim().ToLowerInvariant();
        if (!TabelaRegex.IsMatch(r.Tabela)) throw new CargaFailure("Pedido de carga invalido: tabela fora do padrao aceito.", false);
        r.Pdv = Json.Str(body, "pdv", "").Trim();
        if (r.Pdv.Length > 0 && !IpRegex.IsMatch(r.Pdv)) throw new CargaFailure("Pedido de carga invalido: pdv deve ser um endereco IPv4 literal.", false);
        r.Modo = Json.Str(body, "modo", "substituir").Trim().ToLowerInvariant();
        if (r.Modo != "substituir") throw new CargaFailure("Modo de carga nao suportado: " + r.Modo + ".", false);
        return r;
    }
}

public sealed class CargaConfig {
    public bool Enabled;
    public readonly List<string> Tabelas = new List<string>();
    public readonly List<string> Pdvs = new List<string>();
    public string Psql = "";
    public string Pgpass = "";
    public string WorkDir = "";
    public string MasterHost = "localhost";
    public int MasterPort = 5432;
    public string MasterDatabase = "frcaixa_server";
    public string MasterUser = "postgres";
    public string PdvDatabase = "frcaixa";
    public int TimeoutSeconds = 240;

    public static CargaConfig Load(string root) {
        var c = new CargaConfig();
        string path = Path.Combine(root, "config", "carga.json");
        if (!File.Exists(path)) return c;
        Dictionary<string, object> raw;
        try { raw = Disk.Read(path); }
        catch { throw new CargaFailure("Configuracao de carga ilegivel: config\\carga.json.", false); }
        c.Enabled = Json.Bool(raw, "enabled", false);
        foreach (object item in Json.Array(raw, "tabelas")) {
            string name = Convert.ToString(item, CultureInfo.InvariantCulture).Trim().ToLowerInvariant();
            if (name.Length > 0 && !c.Tabelas.Contains(name)) c.Tabelas.Add(name);
        }
        foreach (object item in Json.Array(raw, "pdvs")) {
            string ip = Convert.ToString(item, CultureInfo.InvariantCulture).Trim();
            if (ip.Length > 0 && !c.Pdvs.Contains(ip)) c.Pdvs.Add(ip);
        }
        c.Psql = Json.Str(raw, "psql", "").Trim();
        c.Pgpass = Json.Str(raw, "pgpass", "").Trim();
        c.WorkDir = Json.Str(raw, "work_dir", "").Trim();
        c.MasterHost = Json.Str(raw, "master_host", "localhost").Trim();
        c.MasterPort = Json.Int(raw, "master_port", 5432);
        c.MasterDatabase = Json.Str(raw, "master_database", "frcaixa_server").Trim();
        c.MasterUser = Json.Str(raw, "master_user", "postgres").Trim();
        c.PdvDatabase = Json.Str(raw, "pdv_database", "frcaixa").Trim();
        c.TimeoutSeconds = Json.Int(raw, "timeout_seconds", 240);
        return c;
    }
}

public sealed class CargaResult {
    public string Status = "ERRO";
    public readonly StringBuilder Detail = new StringBuilder();
    public string MasterHash = "";
    public int MasterRows;
}

public static class CargaExecution {
    static string rootOverride = "";
    // A raiz do agente e fixa no start do servico. Sem isso o config cairia em bin\config\carga.json.
    public static void SetRoot(string root) { rootOverride = root==null ? "" : root.TrimEnd('\\'); }
    public static string RootPath() { return rootOverride.Length > 0 ? rootOverride : AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'); }
    public static bool IsTarget(string id) { return id == "carga"; }

    // O catalogo viaja no heartbeat: o painel descobre aqui quais tabelas e quais PDVs
    // a loja aceita, sem CONFIGURACAO duplicada no Lovable.
    public static Dictionary<string, object> CatalogEntry(string root) {
        var entry = new Dictionary<string, object>{
            {"id","carga"},{"kind","process"},{"allowed_operations",new object[]{"start"}},{"allow_force",false},
            {"tables",new object[0]},{"pdvs",new object[0]}
        };
        try {
            var config = CargaConfig.Load(root);
            entry["tables"] = config.Tabelas.ToArray();
            entry["pdvs"] = config.Pdvs.ToArray();
        } catch { }
        return entry;
    }

    // -------------------- execucao de psql --------------------
    sealed class PsqlOutcome {
        public int Code;
        public string Output = "";
        public string Error = "";
        public bool TimedOut;
    }

    static PsqlOutcome RunPsql(string psql, string pgpass, string host, int port, string database, string user, string arguments, string workDir, int timeoutSeconds, string options = "") {
        var start = new ProcessStartInfo(psql);
        start.Arguments = "-w -h \"" + host + "\" -p " + port.ToString(CultureInfo.InvariantCulture) + " -U \"" + user + "\" -d \"" + database + "\" " + arguments;
        start.WorkingDirectory = workDir;
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.CreateNoWindow = true;
        start.StandardOutputEncoding = Encoding.UTF8;
        start.StandardErrorEncoding = Encoding.UTF8;
        start.EnvironmentVariables["PGCLIENTENCODING"] = "UTF8";
        start.EnvironmentVariables["PGCONNECT_TIMEOUT"] = "10";
        if (options.Length > 0) start.EnvironmentVariables["PGOPTIONS"] = options;
        if (pgpass.Length > 0) start.EnvironmentVariables["PGPASSFILE"] = pgpass;
        var outcome = new PsqlOutcome();
        using (var process = new Process { StartInfo = start }) {
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var outDone = new System.Threading.ManualResetEvent(false);
            var errDone = new System.Threading.ManualResetEvent(false);
            process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e) { if (e.Data == null) outDone.Set(); else stdout.AppendLine(e.Data); };
            process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e) { if (e.Data == null) errDone.Set(); else stderr.AppendLine(e.Data); };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            var watch = Stopwatch.StartNew();
            while (!process.WaitForExit(200)) {
                if (watch.Elapsed.TotalSeconds > timeoutSeconds) {
                    outcome.TimedOut = true;
                    try { process.Kill(); } catch { }
                    break;
                }
            }
            try { process.WaitForExit(); } catch { }
            outDone.WaitOne(3000);
            errDone.WaitOne(3000);
            outcome.Output = stdout.ToString();
            outcome.Error = stderr.ToString();
            try { outcome.Code = process.ExitCode; } catch { outcome.Code = -1; }
        }
        return outcome;
    }

    static bool Retryable(PsqlOutcome outcome) {
        if (outcome.TimedOut) return true;
        string text = (outcome.Error + " " + outcome.Output).ToLowerInvariant();
        if (text.Contains("could not connect to server")) return true;
        if (text.Contains("connection refused")) return true;
        if (text.Contains("timeout expired")) return true;
        if (text.Contains("server closed the connection")) return true;
        if (text.Contains("lock timeout")) return true;
        if (text.Contains("statement timeout")) return true;
        if (text.Contains("terminating connection")) return true;
        if (text.Contains("the database system is")) return true;
        return false;
    }

    static void Fail(PsqlOutcome outcome, string stage) {
        string detail = (outcome.Error.Length > 0 ? outcome.Error : outcome.Output).Trim();
        if (detail.Length > 400) detail = detail.Substring(0, 400);
        throw new CargaFailure("Falha na etapa " + stage + ": " + detail, Retryable(outcome));
    }

    // -------------------- helpers de SQL --------------------
    sealed class Column {
        public string Name;
        public string Type;
        public bool NotNull;
    }

    // information_schema devolve NULL em character_maximum_length para tipos numericos:
    // concatenar sem COALESCE transformava a linha inteira em NULL e a tabela sumia.
    public static string ColumnsSql(string table) {
        return "SELECT column_name || '|' || data_type || '|' || COALESCE(character_maximum_length::text,'-1') || '|' || COALESCE(numeric_precision::text,'-1') || '|' || COALESCE(numeric_scale::text,'-1') || '|' || is_nullable FROM information_schema.columns WHERE table_schema='public' AND table_name='" + table + "' ORDER BY ordinal_position";
    }

    static List<Column> MasterColumns(CargaConfig config, string table) {
        string sql = ColumnsSql(table);
        var outcome = RunPsql(config.Psql, config.Pgpass, config.MasterHost, config.MasterPort, config.MasterDatabase, config.MasterUser, "-t -A -c \"" + sql + "\"", config.WorkDir, 60);
        if (outcome.Code != 0) Fail(outcome, "leitura das colunas no master");
        var columns = new List<Column>();
        foreach (string line in outcome.Output.Split('\n')) {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            string[] parts = trimmed.Split('|');
            if (parts.Length < 6) throw new CargaFailure("Coluna invalida no master: " + trimmed, false);
            var column = new Column();
            column.Name = parts[0].Trim();
            column.Type = BuildType(parts[1].Trim(), parts[2].Trim(), parts[3].Trim(), parts[4].Trim());
            column.NotNull = parts[5].Trim().ToUpperInvariant() == "NO";
            if (column.Name.Length == 0) continue;
            columns.Add(column);
        }
        if (columns.Count == 0) throw new CargaFailure("Tabela inexistente no master: " + table + ".", false);
        return columns;
    }

    public static string BuildType(string dataType, string charLength, string numericPrecision, string numericScale) {
        if (dataType == "character varying") {
            int length;
            if (int.TryParse(charLength, NumberStyles.Integer, CultureInfo.InvariantCulture, out length) && length > 0) return "character varying(" + length.ToString(CultureInfo.InvariantCulture) + ")";
            return "character varying";
        }
        if (dataType == "character") {
            int length;
            if (int.TryParse(charLength, NumberStyles.Integer, CultureInfo.InvariantCulture, out length) && length > 0) return "character(" + length.ToString(CultureInfo.InvariantCulture) + ")";
            return "character";
        }
        if (dataType == "numeric") {
            int precision;
            if (int.TryParse(numericPrecision, NumberStyles.Integer, CultureInfo.InvariantCulture, out precision) && precision > 0) {
                int realScale;
                if (!int.TryParse(numericScale, NumberStyles.Integer, CultureInfo.InvariantCulture, out realScale)) realScale = 0;
                return "numeric(" + precision.ToString(CultureInfo.InvariantCulture) + "," + realScale.ToString(CultureInfo.InvariantCulture) + ")";
            }
        }
        return dataType;
    }

    static string ColumnList(List<Column> columns) {
        var b = new StringBuilder();
        for (int i = 0; i < columns.Count; i++) {
            if (i > 0) b.Append(", ");
            b.Append(columns[i].Name);
        }
        return b.ToString();
    }

    static string CreateTableSql(string table, List<Column> columns) {
        var b = new StringBuilder();
        b.Append("CREATE TABLE ").Append(table).Append(" (");
        for (int i = 0; i < columns.Count; i++) {
            if (i > 0) b.Append(", ");
            b.Append(columns[i].Name).Append(" ").Append(columns[i].Type);
            if (columns[i].NotNull) b.Append(" NOT NULL");
        }
        b.Append(")");
        return b.ToString();
    }

    // Sessao do hash: sem isso timestamptz::text, float::text e bytea::text mudam entre servidores
    // (timezone, DateStyle, extra_float_digits e bytea_output tem padroes diferentes por versao).
    public const string HashSessionOptions = "-c timezone=UTC -c datestyle=ISO -c extra_float_digits=3 -c bytea_output=hex";

    // Hash da linha sobre bytes UTF8. md5(texto) depende do encoding do servidor: o master pode ser
    // WIN1252 e o PDV UTF8, e os mesmos caracteres geram hashes diferentes.
    public static string RowHashExpression(string[] columnNames) {
        var b = new StringBuilder("md5(convert_to(concat_ws(chr(31), ");
        for (int i = 0; i < columnNames.Length; i++) {
            if (i > 0) b.Append(", ");
            b.Append("coalesce(").Append(columnNames[i]).Append("::text, '~~NULL~~')");
        }
        b.Append("), 'UTF8'))");
        return b.ToString();
    }

    // Hash deterministico do conteudo, independente da ordem fisica das colunas.
    static string ContentHashSql(string table, List<Column> columns) {
        var names = new string[columns.Count];
        for (int i = 0; i < columns.Count; i++) names[i] = columns[i].Name;
        return "SELECT count(*)::text || '|' || COALESCE(md5(string_agg(h, '' ORDER BY h)), '-') FROM (SELECT " + RowHashExpression(names) + " AS h FROM " + table + ") x";
    }

    static string[] ReadHash(string payload) {
        string trimmed = payload.Trim();
        if (trimmed.Length == 0) return new string[] { "-", "-" };
        string[] parts = trimmed.Split('|');
        if (parts.Length < 2) return new string[] { "-", "-" };
        return new string[] { parts[0].Trim(), parts[1].Trim() };
    }

    static int ReadCount(string payload) {
        string trimmed = payload.Trim();
        int value;
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return value;
        return -1;
    }

    // -------------------- execucao --------------------
    public static string Execute(Dictionary<string, object> command, Func<bool> cancelled) {
        var config = CargaConfig.Load(RootPath());
        if (!config.Enabled) throw new CargaFailure("Carga desabilitada neste servidor: config\\carga.json ausente ou enabled=false.", false);
        if (config.Tabelas.Count == 0) throw new CargaFailure("Carga sem allowlist de tabelas neste servidor.", false);
        if (config.Pdvs.Count == 0) throw new CargaFailure("Carga sem lista de PDV neste servidor.", false);
        if (!File.Exists(config.Psql)) throw new CargaFailure("psql nao encontrado no caminho configurado.", false);
        if (config.WorkDir.Length == 0 || !Directory.Exists(config.WorkDir)) throw new CargaFailure("Diretorio de trabalho de carga inexistente: " + config.WorkDir + ".", false);

        var request = CargaRequest.Parse(command);
        if (!config.Tabelas.Contains(request.Tabela)) throw new CargaFailure("Tabela fora da allowlist local: " + request.Tabela + ".", false);

        var targets = new List<string>();
        if (request.Pdv.Length > 0) {
            if (!config.Pdvs.Contains(request.Pdv)) throw new CargaFailure("PDV fora da allowlist local: " + request.Pdv + ".", false);
            targets.Add(request.Pdv);
        } else {
            targets.AddRange(config.Pdvs);
        }

        var watch = Stopwatch.StartNew();
        var blocks = new List<string>();
        bool anyError = false, anyPending = false, anyDone = false;

        var columns = MasterColumns(config, request.Tabela);
        var masterHash = RunPsql(config.Psql, config.Pgpass, config.MasterHost, config.MasterPort, config.MasterDatabase, config.MasterUser,
            "-t -A -c \"" + ContentHashSql(request.Tabela, columns) + "\"", config.WorkDir, 60, HashSessionOptions);
        if (masterHash.Code != 0) Fail(masterHash, "leitura do conteudo no master");
        string[] master = ReadHash(masterHash.Output);
        int masterRows = ReadCount(master[0]);

        foreach (string pdv in targets) {
            if (cancelled()) throw new CargaFailure("Carga cancelada pelo agente.", true);
            var blockWatch = Stopwatch.StartNew();
            try {
                string csv = Path.Combine(config.WorkDir, request.Tabela + "." + pdv.Replace('.', '_') + ".csv");
                string csvForward = csv.Replace('\\', '/');
                string temp = request.Tabela + "_temp";

                string exportPath = Path.Combine(config.WorkDir, request.Tabela + "." + pdv.Replace('.', '_') + ".export.sql");
                File.WriteAllText(exportPath, "\\copy (SELECT " + ColumnList(columns) + " FROM " + request.Tabela + ") TO '" + csvForward + "' WITH CSV HEADER DELIMITER ';'\n", new UTF8Encoding(false));
                var export = RunPsql(config.Psql, config.Pgpass, config.MasterHost, config.MasterPort, config.MasterDatabase, config.MasterUser,
                    "-v ON_ERROR_STOP=1 -f \"" + exportPath + "\"", config.WorkDir, config.TimeoutSeconds);
                try { File.Delete(exportPath); } catch { }
                if (export.Code != 0) Fail(export, "exportacao do master para " + pdv);
                if (!File.Exists(csv)) throw new CargaFailure("CSV nao gerado pelo master para " + pdv + ".", false);

                var pdvConfig = new CargaConfig {
                    Psql = config.Psql, Pgpass = config.Pgpass, WorkDir = config.WorkDir,
                    MasterHost = pdv, MasterPort = config.MasterPort, MasterDatabase = config.PdvDatabase,
                    MasterUser = config.MasterUser, TimeoutSeconds = config.TimeoutSeconds
                };

                var before = RunPsql(config.Psql, config.Pgpass, pdv, config.MasterPort, config.PdvDatabase, config.MasterUser,
                    "-t -A -c \"SELECT count(*) FROM " + request.Tabela + "\"", config.WorkDir, 60);
                int beforeRows = before.Code == 0 ? ReadCount(before.Output) : -1;

                // to_regclass nao existe no PostgreSQL 9.1: a existencia e lida de pg_class.
                var ensure = RunPsql(config.Psql, config.Pgpass, pdv, config.MasterPort, config.PdvDatabase, config.MasterUser,
                    "-t -A -c \"SELECT (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public' AND c.relname='" + request.Tabela + "')::text || '|' || (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public' AND c.relname='" + temp + "')::text\"",
                    config.WorkDir, 60);
                bool needTarget = true, needTemp = true;
                if (ensure.Code == 0) {
                    string[] flags = ensure.Output.Trim().Split('|');
                    if (flags.Length >= 2) {
                        needTarget = flags[0].Trim() == "0";
                        needTemp = flags[1].Trim() == "0";
                    }
                }

                var script = new StringBuilder();
                script.Append("SET lock_timeout = '8s';\n");
                script.Append("SET statement_timeout = '").Append(config.TimeoutSeconds.ToString(CultureInfo.InvariantCulture)).Append("s';\n");
                if (needTarget) script.Append(CreateTableSql(request.Tabela, columns)).Append(";\n");
                if (needTemp) script.Append(CreateTableSql(temp, columns)).Append(";\n");
                script.Append("\\copy ").Append(temp).Append(" (").Append(ColumnList(columns)).Append(") FROM '").Append(csvForward).Append("' WITH CSV HEADER DELIMITER ';';\n");
                script.Append("BEGIN;\n");
                script.Append("TRUNCATE ").Append(request.Tabela).Append(";\n");
                script.Append("INSERT INTO ").Append(request.Tabela).Append(" (").Append(ColumnList(columns)).Append(") SELECT ").Append(ColumnList(columns)).Append(" FROM ").Append(temp).Append(";\n");
                script.Append("COMMIT;\n");
                script.Append("TRUNCATE ").Append(temp).Append(";\n");

                string scriptPath = Path.Combine(config.WorkDir, request.Tabela + "." + pdv.Replace('.', '_') + ".sql");
                File.WriteAllText(scriptPath, script.ToString(), new UTF8Encoding(false));

                var apply = RunPsql(config.Psql, config.Pgpass, pdv, config.MasterPort, config.PdvDatabase, config.MasterUser,
                    "-v ON_ERROR_STOP=1 -f \"" + scriptPath + "\"", config.WorkDir, config.TimeoutSeconds);
                if (apply.Code != 0) {
                    try { File.Delete(csv); } catch { }
                    Fail(apply, "aplicacao no PDV " + pdv);
                }

                var after = RunPsql(config.Psql, config.Pgpass, pdv, config.MasterPort, config.PdvDatabase, config.MasterUser,
                    "-t -A -c \"" + ContentHashSql(request.Tabela, columns) + "\"", config.WorkDir, 60, HashSessionOptions);
                if (after.Code != 0) {
                    try { File.Delete(csv); } catch { }
                    Fail(after, "verificacao no PDV " + pdv);
                }
                string[] pdvHash = ReadHash(after.Output);
                int afterRows = ReadCount(pdvHash[0]);
                bool match = master[1] == pdvHash[1] && masterRows == afterRows;
                try { File.Delete(csv); } catch { }
                try { File.Delete(scriptPath); } catch { }

                blocks.Add("[PDV " + pdv + "] LINHAS_MASTER=" + masterRows + " LINHAS_ANTES=" + beforeRows + " LINHAS_DEPOIS=" + afterRows +
                    " HASH_MATCH=" + (match ? "SIM" : "NAO") + " TEMPO_S=" + blockWatch.Elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture));
                if (match) anyDone = true;
                else { anyError = true; blocks.Add("[PDV " + pdv + "] ERRO=divergencia de conteudo apos aplicacao."); }
            } catch (CargaFailure failure) {
                if (failure.Retryable) anyPending = true; else anyError = true;
                blocks.Add("[PDV " + pdv + "] " + (failure.Retryable ? "PENDENTE" : "ERRO") + "=" + failure.Message.Replace("\r", " ").Replace("\n", " "));
            }
        }

        string status = anyError ? "ERRO" : (anyPending ? "PENDENTE" : (anyDone ? "CONCLUIDO" : "ERRO"));
        var b = new StringBuilder();
        b.Append("STATUS=").Append(status).Append("\n");
        b.Append("TABELA=").Append(request.Tabela).Append("\n");
        b.Append("MODO=").Append(request.Modo).Append("\n");
        b.Append("PDVS=").Append(string.Join(",", targets.ToArray())).Append("\n");
        b.Append("TEMPO_S=").Append(watch.Elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture)).Append("\n");
        foreach (string block in blocks) b.Append(block).Append("\n");
        string message = b.ToString();
        if (message.Length > 1900) message = message.Substring(0, 1900);
        if (status == "ERRO") throw new CargaFailure(message, false);
        return message;
    }

    // Disparo local do piloto: mesma allowlist, mesmo SQL e mesmo relatorio do caminho Lovable.
    // Existe para validar a carga antes de o painel estar ligado; nao amplia a superficie remota.
    public static int ExecuteLocal(string root, string payload) {
        SetRoot(root);
        if (payload == null || payload.Trim().Length == 0) {
            Console.Error.WriteLine("STATUS=ERRO");
            Console.Error.WriteLine("uso: InfraMonitor.Agent.exe --root <agente> --carga {\"tabela\":\"<tabela>\",\"pdv\":\"<ipv4>\"}");
            return 2;
        }
        try {
            string report = Execute(new Dictionary<string, object>{{"reason", payload}}, () => false);
            Console.WriteLine(report);
            return 0;
        } catch (CargaFailure failure) {
            Console.Error.WriteLine("STATUS=ERRO");
            Console.Error.WriteLine(failure.Message);
            return 1;
        } catch (Exception e) {
            Console.Error.WriteLine("STATUS=ERRO");
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }
}
}
