using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LeadStoreAutoBot.Services;

/// <summary>
/// Поддельная CRM «Версия 2» для проверки Selenium-кода без боевого сайта.
///
/// Воспроизводит то, что реально творится на crm.lead.store (снято вживую 2026-08-21):
///  • внешняя страница почти пустая, весь интерфейс внутри &lt;iframe id="visit-rt"&gt;;
///  • разметка PrimeVue: p-button / p-dialog / p-checkbox-input / p-textarea /
///    p-select-option / p-tree-node-label;
///  • у полей нет id и label[for], опознаются по тексту подписи;
///  • в таблице колонка «Название» пятая, а не третья;
///  • выпадашка источников рендерится в body фрейма, а не внутрь диалога;
///  • интерфейс «задумчивый»: диалог, дерево и галки отзываются с задержкой.
///
/// Свой TcpListener, а не HttpListener — тот требует регистрации URL-префикса
/// и без прав администратора падает.
///
/// Внешняя и внутренняя страницы на одном origin, поэтому localStorage у них
/// общий: снаружи можно прочитать то, что сохранила форма внутри фрейма.
/// </summary>
public sealed class MockCrmServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly int _slowMs;
    private readonly bool _breakAddButton;
    private readonly bool _rejectSave;

    /// <summary>Перевод строки для HTTP-заголовков.</summary>
    private static readonly string Crlf = new(new[] { (char)13, (char)10 });

    private const string SaveOkJson     = @"{""success"":true,""id"":1}";
    private const string SaveRejectJson = @"{""error"":""создание проектов сейчас запрещено""}";

    public string BaseUrl { get; }

    /// <param name="slowMs">Базовая «задумчивость» интерфейса, мс.</param>
    /// <param name="breakAddButton">
    /// Отдать страницу БЕЗ кнопки «Добавить проект» — имитация очередной смены
    /// вёрстки. Нужно чтобы проверять диагностику, а не только счастливый путь.
    /// </param>
    /// <param name="rejectSave">
    /// Отвечать на сохранение отказом — как боевая CRM, которая молча не создаёт
    /// проект. Нужно чтобы проверить, что бот это ловит, а не рапортует об успехе.
    /// </param>
    public MockCrmServer(int slowMs = 400, bool breakAddButton = false, bool rejectSave = false)
    {
        _slowMs = slowMs;
        _breakAddButton = breakAddButton;
        _rejectSave = rejectSave;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://127.0.0.1:{port}";
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                var buf = new byte[8192];
                int n = await stream.ReadAsync(buf, _cts.Token);
                if (n <= 0) return;
                var firstLine = Encoding.ASCII.GetString(buf, 0, n).Split('\n')[0];

                bool favicon = firstLine.Contains("/favicon.ico");
                bool save    = firstLine.Contains("rt-project-save");
                bool inner   = firstLine.Contains("/iframe");

                string payload;
                string ctype = "text/html; charset=utf-8";
                if (save)
                {
                    // Отвечаем как настоящая CRM: успех или отказ — бот обязан различать.
                    payload = _rejectSave
                        ? SaveRejectJson
                        : SaveOkJson;
                    ctype = "application/json; charset=utf-8";
                }
                else payload = inner ? InnerHtml(_slowMs, _breakAddButton) : OuterHtml;

                var body = favicon ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(payload);
                var status = favicon ? "404 Not Found" : "200 OK";

                var head = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status}\r\n" +
                    $"Content-Type: {ctype}{Crlf}" +
                    $"Content-Length: {body.Length}\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "Connection: close\r\n\r\n");

                await stream.WriteAsync(head, _cts.Token);
                if (body.Length > 0) await stream.WriteAsync(body, _cts.Token);
                await stream.FlushAsync(_cts.Token);
            }
        }
        catch { /* браузер оборвал соединение */ }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }

    private static string InnerHtml(int slow, bool breakAddButton)
    {
        var html = InnerTemplate.Replace("__SLOW__", slow.ToString());
        if (breakAddButton)
            html = html.Replace(">Добавить проект<", ">Создать заявку<");
        return html;
    }

    /// <summary>Внешняя оболочка: меню и iframe — как в настоящей CRM.</summary>
    private const string OuterHtml = @"<!doctype html>
<html lang='ru'><head><meta charset='utf-8'><title>LEADSTORE</title>
<style>body{margin:0;font-family:sans-serif}nav{padding:8px;background:#222;color:#fff}
iframe{width:100%;height:900px;border:0}</style></head><body>
<nav>LEADSTORE — Мои проекты</nav>
<iframe id='visit-rt' src='/iframe/#/visit/rt'></iframe>
<script>
// Внешняя и внутренняя страницы на одном origin, значит localStorage общий.
window.__getSaved   = function(){ try { return JSON.parse(localStorage.getItem('saved')||'[]'); } catch(e){ return []; } };
window.__clearSaved = function(){ localStorage.removeItem('saved'); };
</script>
</body></html>";

    private const string InnerTemplate = @"<!doctype html>
<html lang='ru'><head><meta charset='utf-8'><title>Мои проекты</title>
<style>
 body{font-family:sans-serif;margin:12px;background:#f5f7fa}
 .hidden{display:none}
 .row{margin:8px 0;display:flex;align-items:center;gap:8px;flex-wrap:wrap}
 label.cb{display:inline-flex;cursor:pointer;align-items:center;gap:4px;margin-right:8px}
 .p-checkbox-input{width:18px;height:18px}
 .p-select{border:1px solid #bbb;padding:4px 8px;min-width:120px;cursor:pointer;display:inline-block}
 .p-select-option{padding:6px;cursor:pointer;list-style:none;border-bottom:1px solid #eee}
 #overlay{position:absolute;background:#fff;border:1px solid #999;z-index:99}
 table{border-collapse:collapse;margin-top:12px;font-size:12px}
 td,th{border:1px solid #ccc;padding:3px 8px}
 .p-dialog{border:1px solid #999;background:#fff;padding:14px;margin-top:12px;max-width:900px}
 .p-tree-node-content{padding:3px;display:flex;align-items:center;gap:6px}
</style></head><body>

<div id='listArea' class='hidden'>
  <button class='p-button p-component p-button-secondary p-button-sm' onclick='openDialog()'><span class='p-button-label'>Добавить проект</span></button>
  <table class='p-datatable-table'>
    <thead><tr><th></th><th>id</th><th>Статус отправки</th><th>Тег</th><th>Название</th><th>Поставщик</th><th>Лимит</th></tr></thead>
    <tbody id='rows'></tbody>
  </table>
</div>

<div id='dialog' class='p-dialog p-component hidden'>
  <div class='row'><label class='cb'><input type='checkbox' class='p-checkbox-input'><span>Активный</span></label></div>
  <div class='row'><span class='inline-flex'>Тег</span><input class='p-inputtext p-component p-inputtext-sm' id='i_tag'></div>
  <div class='row'><span class='inline-flex'>Источник данных</span><span id='opsBox'></span></div>
  <div class='row'><span class='inline-flex'>Название проекта</span><input class='p-inputtext p-component p-inputtext-sm' id='i_name'></div>
  <div class='row'><span class='inline-flex'>Источники сбора</span>
    <div class='p-select p-component' onclick='openDrop(this)'><span class='p-select-label' id='srcLabel'></span></div>
  </div>
  <div class='row'><span class='inline-flex'>Регион</span>
    <input class='p-inputtext p-component p-tree-filter-input' placeholder='Фильтр по регионам' id='i_reg' oninput='filterTree()'>
  </div>
  <div id='tree'></div>
  <div class='row'><span class='inline-flex'>Список сайтов</span></div>
  <textarea class='p-textarea p-component' id='i_ph' placeholder='Вставьте домены. В каждой строчке по одному домену.'></textarea>
  <div class='row'><span class='inline-flex'>Лимит в день</span><input class='p-inputtext p-component p-filled' id='i_lim' value='10'></div>
  <div class='row'><span class='inline-flex'>Дни получения номеров</span><span id='daysBox'></span></div>
  <div class='row'>
    <button class='p-button p-component p-button-secondary' onclick='save()'><span class='p-button-label'>Сохранить</span></button>
    <button class='p-button p-component p-button-secondary' onclick='closeDialog()'><span class='p-button-label'>Отмена</span></button>
    <button class='p-button p-component p-button-sm' onclick='saveTpl()'><span class='p-button-label'>Сохранить шаблон</span></button>
  </div>
</div>

<script>
var SLOW = __SLOW__;
var seed = 12345;
function rnd(){ seed = (seed*1103515245 + 12345) & 0x7fffffff; return seed / 0x7fffffff; }
function jitter(base){ return Math.round(base * (0.6 + rnd()*0.8)); }

function loadSaved(){ try { return JSON.parse(localStorage.getItem('saved')||'[]'); } catch(e){ return []; } }
function pushSaved(r){ var a=loadSaved(); a.push(r); localStorage.setItem('saved', JSON.stringify(a)); }
window.__getSaved   = loadSaved;
window.__clearSaved = function(){ localStorage.removeItem('saved'); };

var REGIONS = {'Центральный федеральный округ': ['г. Москва','Брянская обл.','Тульская обл.','Рязанская обл.'],
               'Южный федеральный округ': ['Краснодарский край','Ростовская обл.']};
var DAYS = ['Пн.','Вт.','Ср.','Чт.','Пт.','Сб.','Вс.'];
var OPS  = ['B1','B2','B3','B8'];
var SRC  = ['Сайты','Звонки','СМС','Ретро сайты','Ретро звонки'];

function mkCheckbox(text, checked){
  var l=document.createElement('label'); l.className='cb';
  var i=document.createElement('input'); i.type='checkbox'; i.className='p-checkbox-input'; i.checked=!!checked;
  var s=document.createElement('span'); s.textContent=text;
  // Vue-подобное поведение: браузерный тоггл отменяем, состояние ставит «модель»
  // с задержкой. Состояние держим в переменной — читать i.checked внутри
  // обработчика нельзя, там уже лежит новое значение, которое preventDefault откатит.
  var state = !!checked;
  i.addEventListener('click', function(e){
    e.preventDefault();
    var target = !state;
    setTimeout(function(){ state = target; i.checked = target; }, jitter(SLOW*0.15));
  });
  l.appendChild(i); l.appendChild(s);
  return l;
}

function buildTree(){
  var t=document.getElementById('tree'); t.innerHTML='';
  Object.keys(REGIONS).forEach(function(district){
    var wrap=document.createElement('div'); wrap.className='district';
    var head=document.createElement('div'); head.className='p-tree-node-content';
    head.innerHTML=""<button class='p-tree-node-toggle-button'>+</button><span class='p-tree-node-label'>""+district+""</span>"";
    var kids=document.createElement('div'); kids.className='kids hidden';
    REGIONS[district].forEach(function(r){
      var row=document.createElement('div'); row.className='p-tree-node-content';
      row.innerHTML=""<input type='checkbox' class='p-checkbox-input'><span class='p-tree-node-label'>""+r+""</span>"";
      kids.appendChild(row);
    });
    head.querySelector('button').addEventListener('click', function(){
      setTimeout(function(){ kids.classList.remove('hidden'); }, jitter(SLOW*0.3));
    });
    wrap.appendChild(head); wrap.appendChild(kids); t.appendChild(wrap);
  });
}

function filterTree(){
  var v=document.getElementById('i_reg').value.trim();
  setTimeout(function(){
    document.querySelectorAll('#tree .district').forEach(function(w){
      var any=false;
      w.querySelectorAll('.kids .p-tree-node-content').forEach(function(row){
        var lbl=row.querySelector('.p-tree-node-label').textContent;
        var hit = (v==='' || lbl.indexOf(v)>=0);
        row.style.display = hit ? '' : 'none';
        if(hit) any=true;
      });
      w.style.display = (v==='' || any) ? '' : 'none';
    });
  }, jitter(SLOW*0.7));
}

function openDialog(){
  setTimeout(function(){
    var d=document.getElementById('dialog');
    document.getElementById('i_tag').value='';
    document.getElementById('i_name').value='';
    document.getElementById('i_ph').value='';
    document.getElementById('i_lim').value='10';
    document.getElementById('srcLabel').textContent='';
    document.getElementById('i_reg').value='';
    buildTree();
    var ob=document.getElementById('opsBox'); ob.innerHTML='';
    OPS.forEach(function(o,i){ ob.appendChild(mkCheckbox(o, i===0)); });   // B1 включён по умолчанию
    var db=document.getElementById('daysBox'); db.innerHTML='';
    DAYS.forEach(function(x,i){ db.appendChild(mkCheckbox(x, i<5)); });    // Пн-Пт по умолчанию
    d.classList.remove('hidden');
  }, jitter(SLOW));
}
function closeDialog(){ document.getElementById('dialog').classList.add('hidden'); killOverlay(); }
function saveTpl(){ /* шаблон — не наш случай */ }

function killOverlay(){ var o=document.getElementById('overlay'); if(o) o.remove(); }
function openDrop(host){
  setTimeout(function(){
    killOverlay();
    var ul=document.createElement('ul'); ul.id='overlay'; ul.style.padding='0';
    var r=host.getBoundingClientRect();
    ul.style.left=(r.left+window.scrollX)+'px'; ul.style.top=(r.bottom+window.scrollY)+'px';
    SRC.forEach(function(s){
      var li=document.createElement('li'); li.className='p-select-option'; li.textContent=s;
      li.addEventListener('click', function(){
        document.getElementById('srcLabel').textContent=s;
        setTimeout(killOverlay, jitter(SLOW*0.25));
      });
      ul.appendChild(li);
    });
    document.body.appendChild(ul);   // как в PrimeVue — в body, а не внутрь диалога
  }, jitter(SLOW*0.5));
}

function checkedTexts(boxId){
  var out=[];
  document.querySelectorAll('#'+boxId+' label.cb').forEach(function(l){
    if(l.querySelector('input').checked) out.push(l.querySelector('span').textContent);
  });
  return out;
}

function save(){
  var rec={
    tag:   document.getElementById('i_tag').value,
    name:  document.getElementById('i_name').value,
    src:   document.getElementById('srcLabel').textContent,
    phone: document.getElementById('i_ph').value,
    limit: document.getElementById('i_lim').value,
    days:  checkedTexts('daysBox'),
    ops:   checkedTexts('opsBox'),
    regions: (function(){ var o=[];
      document.querySelectorAll('#tree .kids .p-tree-node-content').forEach(function(row){
        var cb=row.querySelector('input[type=checkbox]');
        if(cb && cb.checked) o.push(row.querySelector('.p-tree-node-label').textContent);
      }); return o; })()
  };
  // Настоящий запрос — чтобы бот мог прочитать ответ сервера, как в боевой CRM
  var x=new XMLHttpRequest();
  x.open('POST','/admin/visit/rt-project-save');
  x.setRequestHeader('Content-Type','application/json');
  x.onloadend=function(){
    var ok=false;
    try{ ok = JSON.parse(x.responseText).success === true; }catch(e){}
    if(ok){ pushSaved(rec); renderRows(); }
    setTimeout(closeDialog, jitter(SLOW*1.2));   // диалог закрывается в любом случае
  };
  x.send(JSON.stringify(rec));
}

function renderRows(){
  var tb=document.getElementById('rows'); tb.innerHTML='';
  var all=loadSaved();
  all.forEach(function(r,i){
    var tr=document.createElement('tr');
    tr.innerHTML='<td></td><td>'+(i+1)+'</td><td>отправлен</td><td>'+r.tag+'</td><td>'+r.name+'</td><td>—</td><td>'+r.limit+'</td>';
    tb.appendChild(tr);
  });
  if(!all.length){
    var tr=document.createElement('tr'); tr.innerHTML='<td colspan=7>Нет данных</td>'; tb.appendChild(tr);
  }
}

setTimeout(function(){
  renderRows();
  document.getElementById('listArea').classList.remove('hidden');
}, jitter(SLOW*0.8));
</script>
</body></html>";
}
