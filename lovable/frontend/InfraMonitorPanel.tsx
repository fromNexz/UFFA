import React,{useCallback,useEffect,useMemo,useState} from 'react';

type AuthClient={auth:{getSession:()=>Promise<{data:{session:{access_token:string}|null}}>}};
type Host={id:string;hostname:string;store_name:string;legacy_host_id:string|null;last_seen_at:string|null;last_metrics_at:string|null;last_ips_at:string|null;last_processes_at:string|null;agent_version:string|null;agent_health:any;intervals:Record<string,number>;catalog:{id:string;kind:string;allowed_operations:string[];allow_force:boolean;tables?:string[];pdvs?:string[]}[]};
const date=(s?:string|null)=>s?new Date(s).toLocaleString('pt-BR'):'Ainda não recebido';
const initialIntervals={metrics:3600,ips:3600,processes:3600,poll:60,heartbeat:300};
const labels:Record<string,string>={metrics:'Métricas',ips:'IPs',processes:'Processos',poll:'Consulta de comandos',heartbeat:'Heartbeat'};
const operations:Record<string,string>={start:'Iniciar',stop:'Parar',restart:'Reiniciar',kill:'Encerrar à força'};

type CargaState='Concluído'|'Pendente'|'Erro'|'—';
// O agente devolve STATUS=<CONCLUIDO|PENDENTE|ERRO> na primeira linha da mensagem.
// A coluna status do comando diz se o agente ainda não respondeu.
function cargaEstado(c:any):CargaState{
 if(c.status==='pending'||c.status==='dispatched')return 'Pendente';
 if(c.status==='expired')return 'Erro';
 const m=String(c.message??'');
 const hit=/^STATUS=(CONCLUIDO|PENDENTE|ERRO)/m.exec(m);
 if(hit)return hit[1]==='CONCLUIDO'?'Concluído':hit[1]==='PENDENTE'?'Pendente':'Erro';
 if(c.result==='error')return 'Erro';
 if(c.result==='ok')return 'Concluído';
 return '—';
}
function cargaLinhas(c:any):string[]{
 return String(c.message??'').split(/\r?\n/).filter(l=>l.startsWith('[PDV ')||l.startsWith('STATUS=')||l.startsWith('TABELA='));
}

export function InfraMonitorPanel({supabase,apiBaseUrl}:{supabase:AuthClient;apiBaseUrl:string}){
 const [hosts,setHosts]=useState<Host[]>([]),[legacy,setLegacy]=useState<{id:string;hostname:string}[]>([]),[selected,setSelected]=useState(''),[detail,setDetail]=useState<any>(null);
 const [error,setError]=useState(''),[busy,setBusy]=useState(false),[notice,setNotice]=useState(''),[code,setCode]=useState('');
 const [create,setCreate]=useState({hostname:'',store_name:'',legacy_host_id:'',existing_token_sha256:''});
 const [ip,setIp]=useState({ip:'',name:'',description:'',ports:'',enabled:true,interval_seconds:''});
 const [settings,setSettings]=useState<Record<string,number>>(initialIntervals);
 const [action,setAction]=useState<{target_id:string;operation:string}|null>(null),[reason,setReason]=useState('');
 const [carga,setCarga]=useState({tabela:'',pdv:''});
 const call=useCallback(async(route:string,body?:unknown)=>{
  const {data}=await supabase.auth.getSession();if(!data.session)throw new Error('Entre com uma conta administrativa.');
  const response=await fetch(`${apiBaseUrl.replace(/\/$/,'')}/${route}`,{method:body===undefined?'GET':'POST',headers:{Authorization:`Bearer ${data.session.access_token}`,Accept:'application/json',...(body===undefined?{}:{'Content-Type':'application/json'})},body:body===undefined?undefined:JSON.stringify(body)});
  const result=await response.json();if(!response.ok)throw new Error(`${result.error??'Falha'} (HTTP ${response.status})`);return result;
 },[apiBaseUrl,supabase]);
 const reload=useCallback(async()=>{const r=await call('admin/hosts');setHosts(r.hosts);setLegacy(r.legacy_hosts);if(selected){const d=await call(`admin/detail?host_id=${encodeURIComponent(selected)}`);setDetail(d);}},[call,selected]);
 const cargas=useMemo(()=>((detail?.commands??[]) as any[]).filter(c=>c.target_id==='carga'),[detail]);
 const cargaAtiva=cargas.some(c=>c.status==='pending'||c.status==='dispatched');
 useEffect(()=>{let live=true;const refresh=()=>reload().catch(e=>{if(live)setError(e.message);});void refresh();const timer=setInterval(refresh,cargaAtiva?6000:30000);return()=>{live=false;clearInterval(timer);};},[reload,cargaAtiva]);
 useEffect(()=>{setSettings(detail?.host?.intervals??initialIntervals);},[detail?.host?.id,detail?.host?.intervals?.metrics,detail?.host?.intervals?.ips,detail?.host?.intervals?.processes,detail?.host?.intervals?.poll,detail?.host?.intervals?.heartbeat]);
 const perform=async(work:()=>Promise<void>)=>{setBusy(true);setError('');setNotice('');try{await work();await reload();}catch(e){setError(e instanceof Error?e.message:'Falha na operação');}finally{setBusy(false);}};
 const host:Host|undefined=detail?.host?.id===selected?detail.host:undefined;
 const connected=!!host?.last_seen_at&&Date.now()-Date.parse(host.last_seen_at)<Math.max(180,host.intervals.heartbeat*3)*1000;
 const stale=(at:string|null,kind:string)=>!at||Date.now()-Date.parse(at)>(host?.intervals[kind]??3600)*2000;
 const cargaTarget=(host?.catalog??[]).find(t=>t.id==='carga');
 const tabelas=cargaTarget?.tables??[],pdvs=cargaTarget?.pdvs??[];
 const executavel=cargaTarget!==undefined&&tabelas.length>0&&carga.tabela!==''&&connected;
 const enviarCarga=async()=>{await perform(async()=>{const body:any={tabela:carga.tabela,modo:'substituir'};if(carga.pdv)body.pdv=carga.pdv;
   const r=await call('admin/commands',{host_id:host!.id,target_id:'carga',operation:'start',reason:JSON.stringify(body)});
   setNotice(`Carga ${carga.tabela} solicitada. Comando ${r.command_id}. O painel atualiza sozinho; a próxima linha mostra o resultado.`);});};
 return <main className="im-panel">
  <style>{`.im-panel{max-width:1160px;margin:auto;padding:24px;font:15px/1.5 system-ui;color:var(--foreground,#17202a)}.im-panel section{border:1px solid #aaa6;border-radius:12px;padding:20px;margin:16px 0}.im-panel label{display:inline-flex;flex-direction:column;gap:5px;margin:6px 12px 6px 0}.im-panel input,.im-panel select,.im-panel button,.im-panel textarea{font:inherit;padding:8px;border:1px solid #8888;border-radius:6px;background:var(--background,#fff);color:inherit}.im-panel button{cursor:pointer;margin:4px}.im-panel button:disabled{opacity:.5;cursor:wait}.im-panel table{width:100%;border-collapse:collapse}.im-panel td,.im-panel th{text-align:left;padding:10px;border-bottom:1px solid #8884}.im-panel .scroll{overflow:auto}.im-panel pre{white-space:pre-wrap;overflow-wrap:anywhere}.im-panel .error{color:#c12828}.im-panel .warning{color:#9b6100}.im-panel .ok{color:#17804a}.im-panel .code{padding:16px;background:#eee;color:#111;overflow-wrap:anywhere}.im-panel .badge{display:inline-block;padding:2px 10px;border-radius:999px;font-size:13px;font-weight:600;border:1px solid}.im-panel .badge-ok{color:#17804a;border-color:#17804a}.im-panel .badge-warn{color:#9b6100;border-color:#9b6100}.im-panel .badge-err{color:#c12828;border-color:#c12828}.im-panel .badge-none{color:#666;border-color:#999}.im-panel .carga{border-left:3px solid #8888;padding-left:10px;margin:8px 0}@media(max-width:600px){.im-panel{padding:10px}.im-panel label{display:flex}.im-panel section{padding:12px}}`}</style>
  <h1>Infra Monitor UFFA</h1><p>Conectividade do agente, coletas e operações autorizadas por loja.</p>
  {error&&<p role="alert" className="error">{error}</p>}{notice&&<p role="status">{notice}</p>}
  {code&&<section aria-label="Código de instalação"><h2>Código de cadastro</h2><p>Uso único, válido por 30 minutos. Digite-o no instalador da loja; não inclua em tickets ou logs.</p><p className="code">{code}</p><button onClick={()=>setCode('')}>Já guardei — ocultar</button></section>}
  <section><h2>Cadastrar ou migrar uma loja</h2>
   <form onSubmit={e=>{e.preventDefault();void perform(async()=>{const r=await call('admin/hosts',{...create,legacy_host_id:create.legacy_host_id||null,existing_token_sha256:create.existing_token_sha256||null});setCode(r.enrollment_code??'');setSelected(r.host.id);setCreate({hostname:'',store_name:'',legacy_host_id:'',existing_token_sha256:''});setNotice(r.enrollment_code?'Cadastro criado. Use o código no instalador.':'Identidade importada. Execute a instalação em modo Migrate.');});}}>
    <label>Loja<input required maxLength={120} value={create.store_name} onChange={e=>setCreate({...create,store_name:e.target.value})}/></label>
    <label>Nome do servidor<input required maxLength={100} value={create.hostname} onChange={e=>setCreate({...create,hostname:e.target.value})}/></label>
    <label>Vincular cadastro antigo<select value={create.legacy_host_id} onChange={e=>{const h=legacy.find(x=>x.id===e.target.value);setCreate({...create,legacy_host_id:e.target.value,hostname:h?.hostname??create.hostname});}}><option value="">Nova loja</option>{legacy.filter(h=>!hosts.some(x=>x.legacy_host_id===h.id)).map(h=><option key={h.id} value={h.id}>{h.hostname}</option>)}</select></label>
    {create.legacy_host_id&&<label>SHA256 do token antigo (saída de Export-Legacy.ps1)<input pattern="[0-9a-f]{64}" required maxLength={64} autoComplete="off" value={create.existing_token_sha256} onChange={e=>setCreate({...create,existing_token_sha256:e.target.value})}/></label>}
    <button disabled={busy} type="submit">{create.legacy_host_id?'Migrar cadastro':'Cadastrar e gerar código'}</button>
   </form>
  </section>
  <section><h2>Lojas</h2><label>Servidor<select value={selected} onChange={e=>{setSelected(e.target.value);setDetail(null);setAction(null);}}><option value="">Selecione</option>{hosts.map(h=><option key={h.id} value={h.id}>{h.store_name} — {h.hostname}</option>)}</select></label><button disabled={busy} onClick={()=>void perform(async()=>{})}>Atualizar</button>
   {host&&<><p className={connected?'ok':'warning'}>{connected?'Agente conectado recentemente':'Agente sem heartbeat recente'} · versão {host.agent_version??'não recebida'}</p><p>Último heartbeat: {date(host.last_seen_at)}</p>
    {(['metrics','ips','processes'] as const).map(k=><p key={k} className={stale(host[`last_${k}_at`],k)?'warning':''}>{labels[k]}: {date(host[`last_${k}_at`])}</p>)}
    <p>RAM do agente: {host.agent_health?`${(host.agent_health.working_set_bytes/1048576).toFixed(1)} MB working set / ${(host.agent_health.private_bytes/1048576).toFixed(1)} MB privados`:'aguardando medição'}. Meta &lt;50 MB; teto &lt;100 MB.</p>
    {!host.agent_version&&<button disabled={busy} onClick={()=>void perform(async()=>{if(!window.confirm('Emitir novo código para este cadastro ainda não ativado?'))return;const r=await call('admin/enrollment',{host_id:host.id,confirm:true});setCode(r.enrollment_code);})}>Reemitir código não utilizado</button>}
   </>}
  </section>
  {host&&<>
   <section><h2>Intervalos de coleta</h2><form onSubmit={e=>{e.preventDefault();void perform(async()=>{await call('admin/config',{host_id:host.id,intervals:settings});setNotice('Intervalos salvos; o agente recebe na próxima consulta leve.');});}}>{Object.keys(initialIntervals).map(k=><label key={k}>{labels[k]} (segundos)<input type="number" min={k==='poll'?15:k==='heartbeat'?30:60} max={86400} required value={settings[k]} onChange={e=>setSettings({...settings,[k]:Number(e.target.value)})}/></label>)}<button disabled={busy}>Salvar intervalos</button></form></section>
   <section><h2>IPs da loja</h2><p>Sem portas: ICMP. Com portas: todas precisam responder. Intervalo definido acima, padrão de uma hora.</p>
    <form onSubmit={e=>{e.preventDefault();void perform(async()=>{await call('admin/ips',{host_id:host.id,...ip,interval_seconds:ip.interval_seconds?Number(ip.interval_seconds):null,tcp_ports:ip.ports.trim()?ip.ports.split(',').map(p=>Number(p.trim())):[]});setIp({ip:'',name:'',description:'',ports:'',enabled:true,interval_seconds:''});});}}>
     <label>IP<input required value={ip.ip} onChange={e=>setIp({...ip,ip:e.target.value})}/></label><label>Nome<input value={ip.name} maxLength={120} onChange={e=>setIp({...ip,name:e.target.value})}/></label><label>Descrição<input value={ip.description} maxLength={500} onChange={e=>setIp({...ip,description:e.target.value})}/></label><label>Portas TCP separadas por vírgula<input value={ip.ports} onChange={e=>setIp({...ip,ports:e.target.value})}/></label><label>Intervalo próprio (segundos; vazio usa padrão da loja)<input type="number" min={60} max={86400} value={ip.interval_seconds} onChange={e=>setIp({...ip,interval_seconds:e.target.value})}/></label><label>Habilitado<input type="checkbox" checked={ip.enabled} onChange={e=>setIp({...ip,enabled:e.target.checked})}/></label><button disabled={busy}>Salvar IP</button>
    </form><div className="scroll"><table><thead><tr><th>Destino</th><th>Protocolo</th><th>Estado da última coleta</th><th>Verificação</th><th>Ação</th></tr></thead><tbody>{detail.ips.map((r:any)=>{const status=detail.latest.ips?.payload?.ips?.find((p:any)=>p.ip===r.ip.replace(/\/(32|128)$/,''));return <tr key={r.id}><td>{r.name||r.ip}<br/>{r.ip}</td><td>{r.tcp_ports.length?`TCP ${r.tcp_ports.join(', ')}`:'ICMP'}</td><td>{!r.enabled?'Desabilitado':!status?'Sem leitura':status.is_up?'Disponível':'Indisponível'}</td><td>{date(status?.checked_at)}</td><td><button onClick={()=>setIp({ip:r.ip.replace(/\/(32|128)$/,''),name:r.name,description:r.description,ports:r.tcp_ports.join(','),enabled:r.enabled,interval_seconds:r.interval_seconds?.toString()??''})}>Editar</button></td></tr>;})}</tbody></table></div>
   </section>
   <section><h2>Cargas de dados para o PDV</h2><p>O agente replica a tabela do master no PDV sob demanda. Só as tabelas liberadas na loja aparecem abaixo; o pedido leva apenas identificadores, nunca SQL.</p>
    {!cargaTarget&&<p className="warning">Este agente ainda não anuncia a capacidade de carga. Atualize o agente da loja para a versão 2.3.0 ou superior.</p>}
    {cargaTarget&&tabelas.length===0&&<p className="warning">Carga sem tabela liberada nesta loja. Edite <code>config\carga.json</code> no servidor e reinicie o serviço.</p>}
    {cargaTarget&&tabelas.length>0&&<form onSubmit={e=>{e.preventDefault();void enviarCarga();}}>
      <label>Tabela<select required value={carga.tabela} onChange={e=>setCarga({...carga,tabela:e.target.value})}><option value="">Selecione</option>{tabelas.map(t=><option key={t} value={t}>{t}</option>)}</select></label>
      <label>PDV<select value={carga.pdv} onChange={e=>setCarga({...carga,pdv:e.target.value})}><option value="">Todos os PDV da loja</option>{pdvs.map(p=><option key={p} value={p}>{p}</option>)}</select></label>
      <button disabled={busy||!executavel}>{busy?'Enviando…':'Executar carga'}</button>
    </form>}
    <h3>Situação das cargas</h3>
    {!cargas.length&&<p>Nenhuma carga solicitada nesta loja.</p>}
    {cargas.map(c=>{const estado=cargaEstado(c);const cls=estado==='Concluído'?'badge-ok':estado==='Pendente'?'badge-warn':estado==='Erro'?'badge-err':'badge-none';
     return <div key={c.id} className="carga"><span className={`badge ${cls}`}>{estado}</span> <code>{c.id}</code> · {date(c.created_at)} · comando <code>{c.status}</code>
      <div>{cargaLinhas(c).map((l,i)=><div key={i} style={{fontFamily:'ui-monospace,monospace',fontSize:13}}>{l}</div>)}</div>
      {c.message&&!/^STATUS=/m.test(c.message)&&<div style={{whiteSpace:'pre-wrap'}}>{c.message}</div>}
     </div>;})}
   </section>
   <section><h2>Aplicativos e serviços autorizados</h2><p>O catálogo é definido localmente no servidor. Processo ativo e saúde funcional aparecem separadamente; saúde desconhecida não significa aplicação saudável.</p>
    <div className="scroll"><table><thead><tr><th>Alvo</th><th>Estado observado</th><th>Saúde</th><th>PID / executável / início</th><th>Operações</th></tr></thead><tbody>{host.catalog.filter((t:any)=>!['powershell','cmd','carga'].includes(t.id)).map(t=>{const s=detail.latest.processes?.payload?.targets?.find((p:any)=>p.target_id===t.id);return <tr key={t.id}><td>{t.id}<br/>{t.kind}</td><td>{s?.is_running===true?'Em execução':s?.is_running===false?'Parado':'Desconhecido'}<br/>{date(s?.checked_at)}</td><td>{s?.health??'unknown'}</td><td>{s?.processes?.map((p:any)=><div key={p.pid}>{p.pid} · {p.executable}<br/>{date(p.started_at)} · {p.uptime_seconds}s</div>)}</td><td>{t.allowed_operations.filter(o=>o!=='kill'||t.allow_force).map(o=><button key={o} disabled={busy||!connected} onClick={()=>{setAction({target_id:t.id,operation:o});setReason('');}}>{operations[o]}</button>)}</td></tr>;})}</tbody></table></div>
    {action&&<div role="dialog" aria-modal="true" aria-label="Confirmar operação"><h3>{operations[action.operation]} {action.target_id} em {host.store_name}?</h3><label>{['powershell','cmd'].includes(action.target_id)?'Script ou JSON de execução':'Motivo obrigatório'}<textarea minLength={['powershell','cmd'].includes(action.target_id)?1:3} maxLength={['powershell','cmd'].includes(action.target_id)?16000:500} value={reason} onChange={e=>setReason(e.target.value)}/></label><button disabled={busy||reason.trim().length<(['powershell','cmd'].includes(action?.target_id??'')?1:3)} onClick={()=>void perform(async()=>{const r=await call('admin/commands',{host_id:host.id,...action,reason});setAction(null);setNotice(`Comando ${r.command_id} solicitado. Aguarde o resultado confirmado pelo agente.`);})}>Confirmar solicitação</button><button onClick={()=>setAction(null)}>Cancelar</button></div>}
    <h3>Comandos recentes</h3>{detail.commands.filter((c:any)=>c.target_id!=='carga').map((c:any)=><p key={c.id}><code>{c.id}</code> · {c.operation} {c.target_id} · {c.status} · {c.result??'aguardando resultado'}<br/><span style={{whiteSpace:'pre-wrap'}}>{c.message}</span> · {date(c.created_at)}</p>)}
   </section>
   <section><h2>Métricas da última coleta</h2>{detail.latest.metrics?<><p>Coletado: {date(detail.latest.metrics.collected_at)} · recebido: {date(detail.latest.metrics.received_at)}</p><p>CPU: {detail.latest.metrics.payload.metrics.cpu_percent?.toFixed(1)}% · RAM: {detail.latest.metrics.payload.metrics.memory.used_percent?.toFixed(1)}% · uptime: {detail.latest.metrics.payload.metrics.uptime_seconds}s</p>{detail.latest.metrics.payload.metrics.disks?.map((d:any)=><p key={d.name}>{d.name}: {(d.free_bytes/1073741824).toFixed(1)} GB livres / {(d.total_bytes/1073741824).toFixed(1)} GB</p>)}</>:<p>Aguardando coleta.</p>}</section>
   <section><h2>Auditoria</h2>{detail.audit.map((r:any)=><p key={r.id}>{date(r.created_at)} · {r.event} · usuário {r.actor_id??'agente'}<br/>{r.details?.reason??''} {r.details?.result??''}</p>)}</section>
  </>}
 </main>;
}
