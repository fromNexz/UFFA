using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
namespace Uffa.InfraMonitor {
public static class Program {
    public const string Version="2.3.0";
    static volatile bool stop;
    public static int Main(string[] args) {
        if(Array.IndexOf(args,"--service")>=0)return WindowsServiceHost.Run(args);
        return ConsoleMain(args);
    }
    public static void RequestStop() { stop=true; }
    public static int ConsoleMain(string[] args) {
        string root=AppDomain.CurrentDomain.BaseDirectory;bool rootGiven=false;
        for(int i=0;i<args.Length;i++)if(args[i]=="--root"&&i+1<args.Length){root=Path.GetFullPath(args[++i]);rootGiven=true;}
        if(Array.IndexOf(args,"--version")>=0){Console.WriteLine(Version);return 0;}
        int cargaAt=Array.IndexOf(args,"--carga");
        if(cargaAt>=0) {
            // Instalado, o executavel vive em bin\; a raiz do agente e o pai.
            if(!rootGiven){string parent=Path.GetDirectoryName(root.TrimEnd('\\'));if(parent!=null&&Directory.Exists(Path.Combine(parent,"config")))root=parent;}
            string payload=cargaAt+1<args.Length?args[cargaAt+1]:"";
            return CargaExecution.ExecuteLocal(root,payload);
        }
        using(var mutex=new Mutex(false,"Global\\UFFA-"+Disk.Sha256(root.ToLowerInvariant()).Substring(0,20))) {
            bool held=false;try {try{held=mutex.WaitOne(0);}catch(AbandonedMutexException){held=true;}if(!held)return 73;
                Console.CancelKeyPress+=(s,e)=>{e.Cancel=true;stop=true;};return Run(root);
            } catch {try{new AgentLog(root).Event("fatal_startup");}catch{}return 1;}finally{if(held)mutex.ReleaseMutex();}
        }
    }
    static int Run(string root) {
        var cfg=Disk.Read(Path.Combine(root,"config","agent.json"));if(Json.Int(cfg,"schema_version",0)!=2||Json.Array(cfg,"catalog").Length>64)throw new InvalidDataException("Configuração local inválida.");var identity=Disk.Read(Path.Combine(root,"config","identity.json"));Guid host;
        if(!Guid.TryParse(Json.Str(identity,"host_id"),out host)||Json.Str(identity,"token").Length<32)throw new InvalidDataException("Identidade inválida.");
        var log=new AgentLog(root);var api=new Api(Json.Str(cfg,"api_base_url"),identity,Json.Int(cfg,"http_timeout_seconds",15));
        api.Cancelled=()=>stop;
        var intervals=new Intervals();intervals.Apply(Json.Obj(cfg["intervals"]));
        var journal=new CommandJournal(root,host.ToString(),()=>api.ClockUtc);object[] catalog=ScriptExecution.WithCatalog(Json.Array(cfg,"catalog"),root),ips=new object[0];
        var clock=Stopwatch.StartNew();var next=new Dictionary<string,double>{{"heartbeat",0},{"metrics",0},{"processes",0},{"ips",0},{"flush",0},{"memory",10}};
        Task worker=null;bool configured=false;
        object configGate=new object();Dictionary<string,object> pendingConfig=null;
        var ipReadings=new Dictionary<string,object>();var ipStamps=new Dictionary<string,double>();
        string lastIps=Path.Combine(root,"state","ip-readings.json");
        string cache=Path.Combine(root,"state","config-cache.json");string configFingerprint="";
        if(File.Exists(cache))try{var saved=Disk.Read(cache);intervals.Apply(Json.Obj(saved["intervals"]));ips=Json.Array(saved,"ips");if(ips.Length<=128){configured=true;configFingerprint=Json.Stringify(new {intervals=saved["intervals"],ips=ips});}}catch{log.Event("config_cache_invalid");}
        log.Event("started_v"+Version);
        using(var commands=new RemoteCommandWorker(journal,host.ToString(),c=>WindowsMaintenance.Operate(catalog,c,()=>stop,()=>api.ClockUtc,()=>api.LocalClockReliable),record=>{api.Call("agent-action-result","POST",new {command_id=record["command_id"],result=record["result"],message=record["message"]});journal.Ack(record);},code=>log.Event(code),()=>api.ClockUtc)) {
        using(var pullClient=api.CreatePullClient())
        using(var polling=new LongPollWorker(token=>api.Pull(pullClient,token),remote=>{
            if(Json.Int(remote,"schema_version",0)!=2)throw new InvalidDataException("Backend v2 obrigatório.");
            lock(configGate)pendingConfig=remote;
            foreach(object command in Json.Array(remote,"pending_commands")){if(stop)break;try{commands.Enqueue(Json.Obj(command));}catch{log.Event("command_envelope_rejected");}}
        },code=>log.Event(code))) {
        while(!stop) {
            double now=clock.Elapsed.TotalSeconds;
            if(commands.TakeCompleted())next["processes"]=0;
            if(now>=next["memory"]) {
                next["memory"]=now+10;using(var p=Process.GetCurrentProcess()) {
                    // Soft restart threshold, not an OS-enforced memory cap. Keep durable state before exit.
                    if(p.PrivateMemorySize64>80L*1024*1024||p.WorkingSet64>90L*1024*1024) {
                        GC.Collect();GC.WaitForPendingFinalizers();p.Refresh();
                        if(p.PrivateMemorySize64>80L*1024*1024||p.WorkingSet64>90L*1024*1024){log.Event("memory_soft_limit_restart");stop=true;return 75;}
                    }
                }
            }
            Dictionary<string,object> remote;lock(configGate){remote=pendingConfig;pendingConfig=null;}
            if(remote!=null) {
                try {
                    if(Json.Int(remote,"schema_version",0)!=2)throw new InvalidDataException("Backend v2 obrigatório.");
                    var candidate=new Intervals();candidate.Apply(ToObjects(intervals.Values));if(remote.ContainsKey("intervals"))candidate.Apply(Json.Obj(remote["intervals"]));
                    object[] candidateIps=remote.ContainsKey("ips")?Json.Array(remote,"ips"):ips;if(candidateIps.Length>128)throw new InvalidDataException();
                    var keys=new HashSet<string>();foreach(object item in candidateIps){var target=Json.Obj(item);string key=CollectionPolicy.ProbeKey(target);if(!keys.Add(key))throw new InvalidDataException("IP duplicado.");int seconds=Json.Int(target,"interval_seconds",candidate.Values["ips"]);if(seconds!=0&&(seconds<60||seconds>86400))throw new InvalidDataException("Intervalo de IP invalido.");}
                    intervals.Apply(ToObjects(candidate.Values));ips=candidateIps;
                    string fingerprint=Json.Stringify(new {intervals=intervals.Values,ips=ips});if(configFingerprint!=fingerprint){next["ips"]=now;configFingerprint=fingerprint;Disk.Write(cache,new {intervals=intervals.Values,ips=ips});}configured=true;
                } catch {log.Event("poll_config_invalid");}
            }
            if(stop)break;
            if(now>=next["flush"]) {
                next["flush"]=now+15;
                try {
                    foreach(var record in journal.Pending()) {
                        api.Call("agent-action-result","POST",new {command_id=record["command_id"],result=record["result"],message=record["message"]});journal.Ack(record);
                    }
                    if(worker==null||worker.IsCompleted) foreach(string type in new[]{"metrics","ips","processes"}) {
                        string path=Path.Combine(root,"state","outbox",type+".json");
                        if(File.Exists(path)){var body=Disk.Read(path);api.Call(type=="metrics"?"ingest":"agent-status","POST",body);
                            // Producer only starts after previous worker completes; compare IDs before removing snapshot.
                            if(File.Exists(path)&&Json.Str(Disk.Read(path),"observation_id")==Json.Str(body,"observation_id"))File.Delete(path);
                        }
                    }
                }catch(ApiError e){log.Event("outbox_"+"http_"+e.Status+"_"+ApiError.Kind(e.Status));}catch{log.Event("outbox_failed");}
            }
            if(stop)break;
            if(now>=next["heartbeat"]) {
                next["heartbeat"]=now+intervals.Values["heartbeat"];
                try {
                    using(var process=Process.GetCurrentProcess()) {
                        api.Call("agent-heartbeat","POST",new {schema_version=2,at=Disk.Now(),agent_version=Version,hostname=Environment.MachineName,working_set_bytes=process.WorkingSet64,private_bytes=process.PrivateMemorySize64,catalog=CatalogSummary(catalog)});
                    }
                    Disk.Write(Path.Combine(root,"state","health.json"),new {version=Version,last_success_at=Disk.Now()});
                }catch(ApiError e){log.Event("heartbeat_"+"http_"+e.Status+"_"+ApiError.Kind(e.Status));}catch{log.Event("heartbeat_failed");}
            }
            if(worker!=null&&worker.IsCompleted){if(worker.IsFaulted)log.Event("collection_failed");worker.Dispose();worker=null;GC.Collect(0);}
            if(configured&&worker==null) {
                string kind=null;foreach(string k in new[]{"metrics","processes","ips"})if(now>=next[k]){kind=k;break;}
                if(kind!=null) {
                    next[kind]=now+intervals.Values[kind];string selected=kind;object[] targets=ips;int ipDefault=intervals.Values["ips"];
                    if(selected=="ips"){int cadence=targets.Length==0?ipDefault:86400;foreach(object o in targets){int seconds=Json.Int(Json.Obj(o),"interval_seconds",ipDefault);if(seconds==0)seconds=ipDefault;cadence=Math.Min(cadence,Math.Max(60,seconds));}next["ips"]=now+cadence;}
                    worker=Task.Factory.StartNew(()=>{
                        object body;
                        if(selected=="metrics")body=new {schema_version=2,observation_id=Guid.NewGuid().ToString(),metrics=WindowsPlatform.Metrics()};
                        else if(selected=="ips") {
                            var results=new List<object>();var retained=new Dictionary<string,object>();
                            foreach(object o in targets){if(stop)throw new OperationCanceledException();var target=Json.Obj(o);string key=CollectionPolicy.ProbeKey(target);int seconds=Json.Int(target,"interval_seconds",ipDefault);if(seconds==0)seconds=ipDefault;if(seconds<60||seconds>86400)throw new InvalidDataException("Intervalo de IP inválido.");object prior=null;bool due=true;
                                double last;if(ipReadings.TryGetValue(key,out prior)&&ipStamps.TryGetValue(key,out last))due=CollectionPolicy.Due(clock.Elapsed.TotalSeconds,last,seconds);
                                object reading=due?WindowsPlatform.Probe(target,Math.Max(250,Math.Min(3000,Json.Int(cfg,"probe_timeout_ms",1500)))):prior;
                                if(due)ipStamps[key]=clock.Elapsed.TotalSeconds;results.Add(reading);retained[key]=reading;
                            }
                            ipReadings=retained;foreach(string key in new List<string>(ipStamps.Keys))if(!retained.ContainsKey(key))ipStamps.Remove(key);Disk.Write(lastIps,new {ips=results});body=new {schema_version=2,observation_id=Guid.NewGuid().ToString(),kind="ips",checked_at=Disk.Now(),ips=results};
                        }
                        else {var results=new List<object>();foreach(object t in catalog){try{results.Add(WindowsPlatform.Status(Json.Obj(t)));}catch{results.Add(new {target_id=Json.Str(Json.Obj(t),"id"),checked_at=Disk.Now(),is_running=(bool?)null,health="unknown",error="local_configuration_or_access_error"});}}body=new {schema_version=2,observation_id=Guid.NewGuid().ToString(),kind="processes",checked_at=Disk.Now(),targets=results};}
                        Disk.Write(Path.Combine(root,"state","outbox",selected+".json"),body);
                    });
                }
            }
            Thread.Sleep(250);
        }
        return 0;
        }
        }
    }
    static Dictionary<string,object> ToObjects(Dictionary<string,int> values) {var result=new Dictionary<string,object>();foreach(var pair in values)result[pair.Key]=pair.Value;return result;}
    static object CatalogSummary(object[] catalog) {
        var summary=new List<object>();foreach(object o in catalog){var t=Json.Obj(o);var item=new Dictionary<string,object>{{"id",Json.Str(t,"id")},{"kind",Json.Str(t,"kind")},{"allowed_operations",Json.Array(t,"allowed_operations")},{"supported_operations",Json.Array(t,"allowed_operations")},{"allow_force",Json.Bool(t,"allow_force")}};
            if(CargaExecution.IsTarget(Json.Str(t,"id"))){item["tables"]=Json.Array(t,"tables");item["pdvs"]=Json.Array(t,"pdvs");}
            summary.Add(item);}return summary;
    }
}
}
