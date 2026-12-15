namespace ShmViewer.Core.Snapshot;

/// <summary>
/// 스냅샷 HTML의 고정 부분. Head 뒤에 데이터용 script 블록(트리/메타/구조/원본 바이트)이 오고, 마지막에 Tail이 붙는다.
/// 뷰어는 외부 리소스 없이 브라우저만으로 동작하며, 보이는 행만 그리는 가상 스크롤로 큰 구조체도 처리한다.
/// </summary>
internal static class ShmSnapshotHtml
{
    public const string TitlePlaceholder = "{{TITLE}}";

    public const string Head = """
<!DOCTYPE html>
<html lang="ko">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="generator" content="SHM_VIEWER Snapshot">
<title>{{TITLE}}</title>
<style>
:root { --c0: 120px; --c1: 240px; --c2: 260px; }
* { box-sizing: border-box; }
html, body { height: 100%; margin: 0; }
body { display: flex; flex-direction: column; overflow: hidden; background: #1e1e1e; color: #d4d4d4;
       font: 12px Consolas, "D2Coding", "Malgun Gothic", monospace; }
header { padding: 10px 14px 8px; background: #252526; border-bottom: 1px solid #444; }
h1 { margin: 0 0 6px; font-size: 15px; color: #9cdcfe; }
.meta { display: flex; flex-wrap: wrap; gap: 3px 24px; }
.meta span, .kv span { white-space: nowrap; }
.meta b, .kv b { color: #858585; font-weight: normal; margin-right: 6px; }
details.src { margin-top: 6px; color: #858585; }
details.src summary { cursor: pointer; }
details.src div { padding: 2px 0 0 16px; color: #b0b0b0; white-space: pre; overflow-x: auto; max-height: 120px; }
.bar { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; padding: 6px 14px; background: #2d2d30; border-bottom: 1px solid #444; }
.bar .sep { width: 1px; height: 18px; background: #555; margin: 0 6px; }
button, input, select { font: inherit; color: #e0e0e0; background: #3c3c3c; border: 1px solid #555; border-radius: 2px; padding: 3px 10px; }
button { cursor: pointer; }
button:hover { background: #505050; }
button:disabled { opacity: .4; cursor: default; }
input { width: 220px; background: #1e1e1e; }
select { padding: 3px 4px; }
input:focus, select:focus, button:focus-visible { outline: 1px solid #007acc; }
#hits { color: #9d9d9d; min-width: 80px; }
.hint { margin-left: auto; color: #6a6a6a; }
#vp { flex: 1; overflow: auto; overflow-anchor: none; position: relative; outline: none; }
.cols, .row { display: grid; grid-template-columns: var(--c0) var(--c1) var(--c2) minmax(240px, 1fr);
              min-width: calc(var(--c0) + var(--c1) + var(--c2) + 240px); }
.cols { position: sticky; top: 0; z-index: 2; background: #2d2d2d; color: #9cdcfe; font-weight: bold; border-bottom: 1px solid #444; }
.cols > div { position: relative; padding: 4px 6px; white-space: nowrap; overflow: hidden; }
.rz { position: absolute; top: 0; right: 0; width: 5px; height: 100%; cursor: col-resize; border-right: 1px solid #555; }
.rz:hover { background: #007acc; }
#canvas { position: relative; }
#rows { position: absolute; left: 0; right: 0; top: 0; }
.row { height: 20px; line-height: 20px; cursor: default; }
.row:hover { background: #2a2d2e; }
.row.hit { background: #4b3d12; }
.row.sel { background: #264f78; }
.c { overflow: hidden; white-space: nowrap; text-overflow: ellipsis; padding: 0 6px; border-right: 1px solid #333; }
.size { color: #b5cea8; }
.type { color: #4ec9b0; }
.val { border-right: 0; }
.spare .name, .spare .val { color: #808080; }
.tw { display: inline-block; width: 14px; margin-right: 2px; color: #c5c5c5; text-align: center; cursor: pointer; font-size: 9px; }
#detail { height: 170px; overflow: auto; padding: 8px 14px; background: #252526; border-top: 1px solid #444; }
#detail .empty { color: #6a6a6a; }
#detail .path { color: #9cdcfe; font-weight: bold; word-break: break-all; }
.kv { margin-top: 4px; display: flex; flex-wrap: wrap; gap: 2px 22px; }
#detail pre { margin: 6px 0 0; color: #ce9178; font: inherit; }
#err { padding: 20px; color: #f48771; white-space: pre-wrap; }
</style>
</head>
<body>
<header>
  <h1 id="title">SHM Snapshot</h1>
  <div class="meta" id="meta"></div>
  <details class="src" id="src"><summary id="src-title"></summary><div id="src-list"></div></details>
</header>
<div class="bar">
  <button id="expand" type="button">모두 펼치기</button>
  <button id="collapse" type="button">모두 접기</button>
  <span class="sep"></span>
  <select id="scope" title="검색 대상">
    <option value="nt">이름·타입</option>
    <option value="v">값</option>
    <option value="all">이름·타입·값</option>
  </select>
  <input id="q" type="search" placeholder="검색어 입력 후 Enter" spellcheck="false" autocomplete="off">
  <button id="prev" type="button" title="이전 결과 (Shift+Enter)" disabled>&#9664;</button>
  <button id="next" type="button" title="다음 결과 (Enter)" disabled>&#9654;</button>
  <span id="hits"></span>
  <span class="hint">&#8593;&#8595; 이동 · &#8594; 펼치기 · &#8592; 접기 · 더블클릭 펼치기/접기 · Ctrl+F 검색</span>
</div>
<div id="vp" tabindex="0">
  <div class="cols"><div>SIZE (+offset)<span class="rz" data-col="0"></span></div><div>TYPE<span class="rz" data-col="1"></span></div><div>NAME<span class="rz" data-col="2"></span></div><div>VALUE</div></div>
  <div id="canvas"><div id="rows"></div></div>
</div>
<section id="detail"><div class="empty">행을 선택하면 전체 경로와 원본 바이트를 표시합니다.</div></section>

""";

    public const string Tail = """
<script>
(function () {
  'use strict';
  var ROW = 20, MAX_DUMP = 4096, MAX_HEIGHT = 10000000;
  function $(id) { return document.getElementById(id); }
  function readJson(id) { return JSON.parse($(id).textContent); }
  function num(v) { return Number(v).toLocaleString('en-US'); }

  var meta, raw;
  try { meta = readJson('shm-snapshot-meta'); raw = readJson('shm-snapshot-tree'); }
  catch (e) {
    document.body.textContent = '';
    var err = document.createElement('div');
    err.id = 'err';
    err.textContent = '스냅샷 데이터를 읽을 수 없습니다.\n' + e;
    document.body.appendChild(err);
    return;
  }

  // ── 트리 구성 ──
  var S = raw.s, all = [];
  function build(a, parent, depth) {
    var n = { name: S[a[0]], type: S[a[1]], off: a[2], size: a[3], value: S[a[4]], spare: (a[5] & 1) === 1,
              kids: null, parent: parent, depth: depth, open: false, i: all.length };
    all.push(n);
    var k = a[6];
    if (k && k.length) {
      n.kids = new Array(k.length);
      for (var j = 0; j < k.length; j++) n.kids[j] = build(k[j], n, depth + 1);
    }
    return n;
  }
  var root = build(raw.r, null, 0);
  raw = null; S = null;
  root.open = true;

  // ── 상단 정보 ──
  function labeled(parent, label, value) {
    var s = document.createElement('span'), b = document.createElement('b');
    b.textContent = label;
    s.appendChild(b);
    s.appendChild(document.createTextNode(value));
    parent.appendChild(s);
  }
  function fmtTime(t) {
    return String(t || '').replace('T', ' ').replace(/(\.\d{3})\d*/, '$1').replace(/([+-]\d\d:\d\d|Z)$/, '');
  }
  $('title').textContent = 'SHM Snapshot · ' + meta.ShmName;
  labeled($('meta'), 'SHM', meta.ShmName);
  labeled($('meta'), 'Struct', meta.StructName);
  labeled($('meta'), '저장 시각', fmtTime(meta.CapturedAt));
  labeled($('meta'), 'Total Size', num(meta.DataLength) + ' bytes');
  labeled($('meta'), '항목 수', num(all.length));
  $('meta').title = 'SHA-256: ' + meta.DataSha256;
  var files = meta.SourceFiles || [];
  if (files.length) {
    $('src-title').textContent = '구조 출처 파일 ' + files.length + '개';
    $('src-list').textContent = files.join('\n');
  } else {
    $('src').style.display = 'none';
  }

  // ── 가상 스크롤 목록 ──
  var vp = $('vp'), canvas = $('canvas'), body = $('rows'), head = vp.querySelector('.cols');
  var rows = [], selected = null, hits = [], hitSet = null, hitPos = -1, lastQuery = null, queued = false;

  function collect(n, out) {
    out.push(n);
    if (n.open && n.kids) for (var j = 0; j < n.kids.length; j++) collect(n.kids[j], out);
  }
  function rebuild() { var out = []; collect(root, out); rows = out; }
  function schedule() {
    if (queued) return;
    queued = true;
    requestAnimationFrame(function () { queued = false; render(); });
  }
  function cell(r, cls, text) {
    var c = document.createElement('span');
    c.className = 'c ' + cls;
    c.textContent = text;
    if (text) c.title = text;
    r.appendChild(c);
    return c;
  }
  function rowEl(n) {
    var r = document.createElement('div');
    r.className = 'row' + (n.spare ? ' spare' : '') + (hitSet && hitSet.has(n) ? ' hit' : '') + (n === selected ? ' sel' : '');
    r.setAttribute('data-i', n.i);
    cell(r, 'size', n.size + ' (+' + n.off + ')');
    var t = cell(r, 'type', '');
    t.style.paddingLeft = (4 + n.depth * 16) + 'px';
    t.title = n.type;
    var tw = document.createElement('span');
    tw.className = 'tw';
    if (n.kids) tw.textContent = n.open ? '\u25BC' : '\u25B6';
    t.appendChild(tw);
    t.appendChild(document.createTextNode(n.type));
    cell(r, 'name', n.name);
    cell(r, 'val', n.value);
    return r;
  }
  // 브라우저의 요소 높이 상한을 넘지 않도록, 행이 아주 많으면 스크롤 위치를 행 번호로 비율 환산한다.
  function metrics() {
    var view = Math.max(ROW, vp.clientHeight - head.offsetHeight), total = rows.length * ROW;
    var height = Math.min(total, MAX_HEIGHT);
    canvas.style.height = height + 'px';
    var range = Math.max(0, height - view);
    return { view: view, range: range, scaled: total > MAX_HEIGHT, top: Math.min(vp.scrollTop, range) };
  }
  function topIndex(m) {
    if (!m.scaled) return m.top / ROW;
    return m.range > 0 ? m.top / m.range * Math.max(0, rows.length - m.view / ROW) : 0;
  }
  function scrollToIndex(i, m) {
    var target = Math.max(0, i - Math.floor(m.view / ROW / 3));
    vp.scrollTop = m.scaled ? target / Math.max(1, rows.length - m.view / ROW) * m.range : target * ROW;
  }
  function render() {
    var m = metrics(), exact = topIndex(m);
    var first = Math.max(0, Math.floor(exact) - 8);
    var last = Math.min(rows.length, Math.floor(exact) + Math.ceil(m.view / ROW) + 8);
    var frag = document.createDocumentFragment();
    for (var j = first; j < last; j++) frag.appendChild(rowEl(rows[j]));
    body.style.top = (m.top + (first - exact) * ROW) + 'px';
    body.textContent = '';
    body.appendChild(frag);
  }
  function setOpen(n, open) {
    if (!n.kids || n.open === open) return;
    var at = rows.indexOf(n);
    n.open = open;
    if (at < 0) return;
    if (open) {
      var add = [];
      for (var j = 0; j < n.kids.length; j++) collect(n.kids[j], add);
      rows = rows.slice(0, at + 1).concat(add, rows.slice(at + 1));
    } else {
      var end = at + 1;
      while (end < rows.length && rows[end].depth > n.depth) end++;
      rows.splice(at + 1, end - at - 1);
    }
    render();
  }

  // ── 선택과 상세 ──
  var bytes = null;
  function data() {
    if (!bytes) {
      var b = atob($('shm-snapshot-data').textContent.replace(/\s+/g, ''));
      bytes = new Uint8Array(b.length);
      for (var j = 0; j < b.length; j++) bytes[j] = b.charCodeAt(j);
    }
    return bytes;
  }
  function pathOf(n) {
    var parts = [];
    for (var p = n; p.parent; p = p.parent) parts.push(p.name);
    var s = root.name;
    for (var j = parts.length - 1; j >= 0; j--) s += parts[j].charAt(0) === '[' ? parts[j] : '.' + parts[j];
    return s;
  }
  function hex2(v) { return (v < 16 ? '0' : '') + v.toString(16).toUpperCase(); }
  function dump(off, len) {
    var d = data(), end = Math.min(d.length, off + len), out = [];
    for (var a = off; a < end; a += 16) {
      var h = '', s = '';
      for (var j = 0; j < 16; j++) {
        h += a + j < end ? hex2(d[a + j]) + ' ' : '   ';
        if (j === 7) h += ' ';
        if (a + j < end) s += d[a + j] >= 32 && d[a + j] < 127 ? String.fromCharCode(d[a + j]) : '.';
      }
      out.push(('+' + a).padStart(9) + '  ' + h + ' ' + s);
    }
    return out.join('\n');
  }
  function numbers(n) {
    if (n.kids || [1, 2, 4, 8].indexOf(n.size) < 0 || typeof BigInt !== 'function') return null;
    var d = data();
    if (n.off + n.size > d.length) return null;
    var v = BigInt(0), eight = BigInt(8);
    for (var j = n.size - 1; j >= 0; j--) v = (v << eight) | BigInt(d[n.off + j]);
    return {
      dec: v.toString(),
      hex: '0x' + v.toString(16).toUpperCase().padStart(n.size * 2, '0'),
      bin: v.toString(2).padStart(n.size * 8, '0').replace(/(\d{4})(?=\d)/g, '$1 ')
    };
  }
  function line(box, pairs) {
    var d = document.createElement('div');
    d.className = 'kv';
    for (var j = 0; j < pairs.length; j += 2) labeled(d, pairs[j], pairs[j + 1]);
    box.appendChild(d);
  }
  function showDetail(n) {
    var box = $('detail');
    box.textContent = '';
    var p = document.createElement('div');
    p.className = 'path';
    p.textContent = pathOf(n);
    box.appendChild(p);
    line(box, ['TYPE', n.type, 'OFFSET', '+' + n.off, 'SIZE', num(n.size) + ' bytes']);
    if (n.value) line(box, ['VALUE', n.value]);
    var x = numbers(n);
    if (x) line(box, ['원시값(LE) DEC', x.dec, 'HEX', x.hex, 'BIN', x.bin]);
    var len = Math.min(n.size, MAX_DUMP);
    if (len > 0) {
      var pre = document.createElement('pre');
      pre.textContent = dump(n.off, len) + (n.size > len ? '\n... 처음 ' + num(len) + ' bytes만 표시' : '');
      box.appendChild(pre);
    }
  }
  function select(n, reveal) {
    if (!n) return;
    selected = n;
    if (reveal) {
      var changed = false;
      for (var p = n.parent; p; p = p.parent) if (!p.open) { p.open = true; changed = true; }
      if (changed) rebuild();
      var m = metrics(), at = rows.indexOf(n), exact = topIndex(m);
      if (at < exact || at + 1 > exact + m.view / ROW) scrollToIndex(at, m);
    }
    render();
    showDetail(n);
  }
  function rowOf(e) {
    var r = e.target.closest ? e.target.closest('.row') : null;
    return r ? all[+r.getAttribute('data-i')] : null;
  }
  body.addEventListener('mousedown', function (e) { if (e.detail > 1) e.preventDefault(); });
  body.addEventListener('click', function (e) {
    var n = rowOf(e);
    if (!n) return;
    if (e.target.className === 'tw') setOpen(n, !n.open);
    select(n, false);
    vp.focus({ preventScroll: true });
  });
  body.addEventListener('dblclick', function (e) {
    var n = rowOf(e);
    if (n && e.target.className !== 'tw') setOpen(n, !n.open);
  });
  function pageRows() { return Math.max(1, Math.floor(metrics().view / ROW) - 1); }
  vp.addEventListener('keydown', function (e) {
    var at = selected ? rows.indexOf(selected) : -1, next = null;
    switch (e.key) {
      case 'ArrowDown': next = rows[Math.min(rows.length - 1, at + 1)]; break;
      case 'ArrowUp': next = rows[Math.max(0, at - 1)]; break;
      case 'PageDown': next = rows[Math.min(rows.length - 1, at + pageRows())]; break;
      case 'PageUp': next = rows[Math.max(0, at - pageRows())]; break;
      case 'ArrowRight':
        if (!selected) next = rows[0];
        else if (selected.kids && !selected.open) setOpen(selected, true);
        else if (selected.kids) next = selected.kids[0];
        break;
      case 'ArrowLeft':
        if (!selected) next = rows[0];
        else if (selected.kids && selected.open) setOpen(selected, false);
        else if (selected.parent) next = selected.parent;
        break;
      case 'Enter': if (selected && selected.kids) setOpen(selected, !selected.open); break;
      default: return;
    }
    e.preventDefault();
    if (next) select(next, true);
  });
  vp.addEventListener('scroll', schedule);
  window.addEventListener('resize', schedule);

  // ── 모두 펼치기 / 접기 ──
  $('expand').addEventListener('click', function () {
    for (var j = 0; j < all.length; j++) if (all[j].kids) all[j].open = true;
    rebuild();
    render();
  });
  $('collapse').addEventListener('click', function () {
    for (var j = 0; j < all.length; j++) all[j].open = false;
    root.open = true;
    rebuild();
    vp.scrollTop = 0;
    render();
  });

  // ── 검색 ──
  function queryKey() { return $('q').value.trim().toLowerCase() + '\u0000' + $('scope').value; }
  function updateHits(q) {
    $('hits').textContent = hits.length ? (hitPos + 1) + ' / ' + num(hits.length) : (q ? '결과 없음' : '');
    $('prev').disabled = $('next').disabled = hits.length === 0;
  }
  function go(k) {
    if (!hits.length) return;
    hitPos = (k + hits.length) % hits.length;
    updateHits();
    select(hits[hitPos], true);
  }
  function runSearch() {
    var q = $('q').value.trim().toLowerCase(), scope = $('scope').value;
    lastQuery = queryKey();
    hits = []; hitPos = -1; hitSet = null;
    if (q) {
      for (var j = 0; j < all.length; j++) {
        var n = all[j];
        if ((scope !== 'v' && (n.name.toLowerCase().indexOf(q) >= 0 || n.type.toLowerCase().indexOf(q) >= 0)) ||
            (scope !== 'nt' && n.value.toLowerCase().indexOf(q) >= 0)) hits.push(n);
      }
      hitSet = new Set(hits);
    }
    if (hits.length) go(0);
    else { updateHits(q); render(); }
  }
  $('q').addEventListener('keydown', function (e) {
    if (e.key !== 'Enter') return;
    e.preventDefault();
    if (queryKey() !== lastQuery) runSearch();
    else go(hitPos + (e.shiftKey ? -1 : 1));
  });
  $('q').addEventListener('input', function () { if (!$('q').value && lastQuery !== null) runSearch(); });
  $('scope').addEventListener('change', function () { if ($('q').value.trim()) runSearch(); });
  $('prev').addEventListener('click', function () { go(hitPos - 1); });
  $('next').addEventListener('click', function () { go(hitPos + 1); });
  document.addEventListener('keydown', function (e) {
    if ((e.ctrlKey || e.metaKey) && (e.key === 'f' || e.key === 'F')) { e.preventDefault(); $('q').focus(); $('q').select(); }
  });

  // ── 컬럼 폭 조절 ──
  Array.prototype.forEach.call(document.querySelectorAll('.rz'), function (rz) {
    rz.addEventListener('mousedown', function (e) {
      var key = '--c' + rz.getAttribute('data-col'), start = e.clientX, width = rz.parentNode.getBoundingClientRect().width;
      function move(ev) { document.documentElement.style.setProperty(key, Math.max(40, width + ev.clientX - start) + 'px'); }
      function up() { document.removeEventListener('mousemove', move); document.removeEventListener('mouseup', up); }
      document.addEventListener('mousemove', move);
      document.addEventListener('mouseup', up);
      e.preventDefault();
    });
  });

  rebuild();
  render();
  vp.focus({ preventScroll: true });
})();
</script>
</body>
</html>

""";
}
