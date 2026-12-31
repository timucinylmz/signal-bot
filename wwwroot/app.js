const $ = id => document.getElementById(id);
let state = null, whales = null, health = null, selected = null;
const fmt = (n, d = 2) => n == null || !Number.isFinite(Number(n)) ? '—' : Number(n).toLocaleString('tr-TR', { minimumFractionDigits: d, maximumFractionDigits: d });
const pct = n => n == null || !Number.isFinite(Number(n)) ? '—' : `${(Number(n) * 100).toFixed(2)}%`;
const esc = value => String(value ?? '').replace(/[&<>"']/g, char => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[char]));
const shortAddr = a => !a || a.length < 12 ? esc(a) : `${esc(a.slice(0, 6))}…${esc(a.slice(-4))}`;

async function refresh() {
  try {
    const [stateRes, whaleRes, healthRes] = await Promise.all([
      fetch('/api/state', { cache: 'no-store' }),
      fetch('/api/whales', { cache: 'no-store' }),
      fetch('/api/health', { cache: 'no-store' })
    ]);
    if (!stateRes.ok) throw new Error('API');
    state = await stateRes.json();
    whales = whaleRes.ok ? await whaleRes.json() : null;
    health = healthRes.ok ? await healthRes.json() : null;
    $('dot').parentElement.className = 'connection ok';
    const mailNote = health
      ? `E-posta ${health.emailConfigured ? 'hazır' : 'ayarsız'}${health.pendingEmails > 0 ? ` (${health.pendingEmails} bekliyor)` : ''}`
      : 'E-posta —';
    const errNote = health?.lastEmailError ? ' · mail hatası' : health?.lastScanError ? ' · tarama hatası' : '';
    $('updated').textContent = `Güncellendi ${new Date(state.updatedAt).toLocaleTimeString('tr-TR')} · ${mailNote}${errNote}`;
    render();
  } catch (e) {
    $('dot').parentElement.className = 'connection bad';
    $('updated').textContent = 'Bağlantı bekleniyor';
  }
}

function render() {
  const markets = state?.markets || [];
  $('market-count').textContent = markets.length;
  const allSignals = markets.flatMap(m => (m.signals || []).map(s => ({ ...s, coin: m.coin, dex: m.dex }))).sort((a, b) => new Date(b.createdAt) - new Date(a.createdAt));
  const active = allSignals.filter(s => s.status === 'ACTIVE');
  $('active-count').textContent = active.length;
  $('outcomes').textContent = `${allSignals.filter(s => s.status === 'TARGET').length} / ${allSignals.filter(s => s.status.startsWith('STOP')).length}`;
  $('whale-tile').textContent = whales ? `${whales.accounts?.length ?? 0} / ${whales.openPositions?.length ?? 0}` : '—';

  const select = $('market-select');
  const old = selected || select.value;
  if (select.options.length !== markets.length) {
    select.innerHTML = '';
    for (const m of markets) {
      const o = document.createElement('option');
      o.value = m.coin;
      o.textContent = `${m.coin} · ${m.dex || 'native'}`;
      select.append(o);
    }
  }
  if (markets.some(m => m.coin === old)) selected = old;
  else selected = markets[0]?.coin || null;
  select.value = selected || '';
  select.onchange = () => { selected = select.value; render(); };
  const chosen = markets.find(m => m.coin === selected);
  renderMarketTable(markets);
  renderSignals(allSignals);
  renderWhales();
  if (chosen) renderChart(chosen);
}

function renderMarketTable(markets) {
  $('markets').innerHTML = markets.map(m => {
    const t = m.technicals?.['15m'], d = m.marketData, active = (m.signals || []).find(s => s.status === 'ACTIVE');
    const label = active ? `<span class="tag active">${esc(active.direction)}</span>` : `<span class="tag wait">İzlemede</span>`;
    return `<tr data-coin="${esc(m.coin)}"><td><span class="coin">${esc(m.coin)}</span><span class="sub">${esc(m.dex || 'Hyperliquid')}</span></td><td>${fmt(m.price)}<span class="sub">${esc(m.priceSource || '—')}</span></td><td>${t ? fmt(t.rsi, 1) : '—'}</td><td>${t ? `${fmt(t.ema20)} / ${fmt(t.ema50)}` : '—'}</td><td>${t ? fmt(t.histogram, 5) : '—'}</td><td>${d ? pct(d.funding) : '—'}</td><td>${d ? `$${fmt(d.dayNotional, 0)}` : '—'}</td><td>${label}<span class="sub">${esc(m.reason || '')}</span></td></tr>`;
  }).join('');
  document.querySelectorAll('#markets tr').forEach(row => row.onclick = () => { selected = row.dataset.coin; render(); });
}

function renderSignals(signals) {
  $('signals').innerHTML = signals.slice(0, 30).map(s => {
    const cls = s.direction === 'LONG' ? 'long' : 'short';
    const pnl = s.exitPrice == null ? '' : `<span class="sub">Move: ${pct((s.direction === 'LONG' ? 1 : -1) * (s.exitPrice - s.entry) / s.entry)}</span>`;
    return `<div class="signal-card"><div class="signal-top"><span class="signal-name">${esc(s.coin)}<span class="sub">${new Date(s.createdAt).toLocaleString('tr-TR')}</span></span><span class="direction ${cls}">${esc(s.direction)}</span><span class="status">${esc(s.status)}</span></div><div class="signal-grid"><span>Giriş<b>${fmt(s.entry)}</b></span><span>Stop<b>${fmt(s.stop)}</b></span><span>Hedef<b>${fmt(s.target)}</b></span></div>${pnl}</div>`;
  }).join('') || '<div class="empty">Henüz sinyal yok. Bot sadece teyitli MACD kesişimlerinde sinyal üretir.</div>';
}

function renderWhales() {
  if (!whales) {
    $('whale-meta').textContent = 'Balina verisi alınamadı';
    return;
  }
  const scanLabel = whales.scanRunning
    ? 'Haftalık tarama çalışıyor…'
    : whales.lastScanAt && new Date(whales.lastScanAt).getUTCFullYear() > 2000
      ? `Son seçim: ${new Date(whales.lastScanAt).toLocaleString('tr-TR')}`
      : 'İlk seçim bekleniyor';
  const checkLabel = whales.lastCheckAt ? ` · son kontrol: ${new Date(whales.lastCheckAt).toLocaleTimeString('tr-TR')}` : '';
  $('whale-meta').textContent = `${scanLabel}${checkLabel}`;

  const errEl = $('whale-error');
  if (whales.lastError) {
    errEl.hidden = false;
    errEl.textContent = `Son hata: ${whales.lastError}`;
  } else {
    errEl.hidden = true;
    errEl.textContent = '';
  }

  const open = whales.openPositions || [];
  $('whale-open').innerHTML = open.length
    ? open.map(p => {
        const retCls = p.returnPct == null ? '' : p.returnPct >= 0 ? 'pos' : 'neg';
        const retTxt = p.returnPct == null ? '—' : `${p.returnPct >= 0 ? '+' : ''}${p.returnPct.toFixed(2)}%`;
        const dirCls = p.direction === 'LONG' ? 'long' : 'short';
        const url = `https://app.hyperliquid.xyz/explorer/address/${encodeURIComponent(p.address)}`;
        return `<tr><td><span class="coin">${esc(p.coin)}</span>${p.experimental ? ' <span class="tag exp">DENEYSEL</span>' : ''}</td><td><a class="addr" href="${url}" target="_blank" rel="noopener">${shortAddr(p.address)}</a></td><td><span class="direction ${dirCls}">${esc(p.direction)}</span></td><td>${fmt(p.entryPrice)}</td><td>${fmt(p.currentPrice)}</td><td class="${retCls}">${retTxt}</td><td>${new Date(p.openedAt).toLocaleString('tr-TR')}</td></tr>`;
      }).join('')
    : '<tr><td colspan="7" class="muted">Açık bildirilmiş pozisyon yok.</td></tr>';

  const accounts = whales.accounts || [];
  $('whale-accounts').innerHTML = accounts.length
    ? accounts.map(a => {
        const url = `https://app.hyperliquid.xyz/explorer/address/${encodeURIComponent(a.address)}`;
        const badge = a.experimental ? '<span class="tag exp">Deneysel</span>' : '<span class="tag active">Ana liste</span>';
        return `<tr><td><span class="coin">${esc(a.coin)}</span></td><td><a class="addr" href="${url}" target="_blank" rel="noopener">${shortAddr(a.address)}</a></td><td>${badge}</td><td>${esc(a.trips)}</td><td>$${fmt(a.net, 0)}</td><td>${fmt(a.holdHours, 1)} sa</td><td>$${fmt(a.consistency, 0)}</td></tr>`;
      }).join('')
    : '<tr><td colspan="7" class="muted">Henüz seçili hesap yok.</td></tr>';
}

let mountedTradingViewSymbol = '';
function renderChart(m) {
  $('chart-title').textContent = `${m.coin} · ${m.dex || 'native'}`;
  $('price').textContent = fmt(m.price);
  $('price-time').textContent = m.priceUpdatedAt ? `${m.priceSource || '—'} sinyal referansı · ${new Date(m.priceUpdatedAt).toLocaleTimeString('tr-TR')}` : 'Canlı perp fiyatı grafikte gösteriliyor';
  renderFallbackChart(m);
  const host = $('tradingview-chart');
  if (m.tradingViewSymbol && mountedTradingViewSymbol !== m.tradingViewSymbol) {
    mountedTradingViewSymbol = m.tradingViewSymbol;
    const params = new URLSearchParams({ frameElementId: 'tv-chart', symbol: m.tradingViewSymbol, interval: '60', range: '1M', theme: 'light', style: '1', locale: 'tr', toolbarbg: 'f3f6fa', hide_top_toolbar: '0', hide_legend: '0', save_image: '0', allow_symbol_change: '0', hideideas: '1', hide_side_toolbar: '1', withdateranges: '1' });
    host.classList.remove('tv-loaded');
    host.innerHTML = `<iframe class="tv-frame" title="${esc(m.coin)} Hyperliquid perpetual fiyat grafiği" src="https://www.tradingview.com/widgetembed/?${params}" allowfullscreen loading="eager" referrerpolicy="strict-origin-when-cross-origin"></iframe><a class="tv-fallback" href="https://www.tradingview.com/chart/?symbol=${encodeURIComponent(m.tradingViewSymbol)}" target="_blank" rel="noopener">TradingView'de aç ↗</a>`;
    const frame = host.querySelector('iframe');
    frame.addEventListener('load', () => { try { const href = frame.contentWindow.location.href; if (href && href !== 'about:blank') host.classList.add('tv-loaded'); } catch { host.classList.add('tv-loaded'); } });
  }
  const t = m.technicals || {}, intervals = [['15m', '15 dk'], ['1h', '1 sa'], ['4h', '4 sa'], ['1d', '1 gün']];
  $('metrics').innerHTML = intervals.map(([key, label]) => { const x = t[key]; return `<div class="metric"><span>${label} · RSI ${x ? fmt(x.rsi) : '—'}</span><b>EMA ${x ? `${fmt(x.ema20)} / ${fmt(x.ema50)}` : '—'}</b><small>MACD ${x ? `${fmt(x.macd)} / ${fmt(x.macdSignal)}` : '—'}</small>${x ? `<small>Mum: ${esc(x.candlePattern || '—')} · Fib: ${fmt(x.fib382)} / ${fmt(x.fib50)} / ${fmt(x.fib618)}</small>` : ''}</div>`; }).join('');
}

function renderFallbackChart(m) {
  const canvas = $('fallback-chart'), wrap = canvas.parentElement, rect = wrap.getBoundingClientRect(), dpr = window.devicePixelRatio || 1;
  if (rect.width < 5 || rect.height < 5) return;
  canvas.width = Math.max(1, rect.width * dpr);
  canvas.height = Math.max(1, rect.height * dpr);
  const ctx = canvas.getContext('2d');
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  const w = rect.width, h = rect.height;
  const candles = (m.candles || []).slice(-720).filter(c => c.close > 0);
  ctx.clearRect(0, 0, w, h);
  ctx.fillStyle = '#fff';
  ctx.fillRect(0, 0, w, h);
  if (candles.length < 2) {
    ctx.fillStyle = '#64748b';
    ctx.font = '13px Segoe UI';
    ctx.fillText('Mum verisi bekleniyor. TradingView perp grafiğini ayrı sekmede açabilirsiniz.', 18, 30);
    $('chart-caption').textContent = 'TradingView bağlantısı kurulamadığında botun yerel mum verisi gösterilir.';
    return;
  }
  $('chart-caption').textContent = `Yerel yedek mum grafiği · ${m.priceSource || 'market API'} · son ${candles.length} mum`;
  const highs = candles.map(c => Number(c.high)), lows = candles.map(c => Number(c.low)), volumes = candles.map(c => Number(c.volume) || 0);
  let min = Math.min(...lows), max = Math.max(...highs);
  const pad = (max - min) * 0.08 || 1;
  min -= pad; max += pad;
  const L = 76, R = 16, T = 18, B = 30, VH = Math.min(54, h * 0.14), PH = h - T - B - VH, PW = w - L - R, step = PW / candles.length, body = Math.max(1, Math.min(8, step * 0.66));
  const y = v => T + (max - v) / (max - min) * PH;
  ctx.font = '10px Segoe UI';
  ctx.textBaseline = 'middle';
  for (let j = 0; j < 5; j++) {
    const value = max - j * (max - min) / 4, yy = y(value);
    ctx.strokeStyle = '#e8edf3';
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(L, yy);
    ctx.lineTo(w - R, yy);
    ctx.stroke();
    ctx.fillStyle = '#68778a';
    ctx.fillText(fmt(value), 5, yy);
  }
  const maxVol = Math.max(...volumes, 1), volumeTop = T + PH + 9, volumeHeight = VH - 12;
  candles.forEach((c, i) => {
    const cx = L + (i + 0.5) * step, up = c.close >= c.open, color = up ? '#15956b' : '#d84c61';
    const high = y(c.high), low = y(c.low), open = y(c.open), close = y(c.close);
    ctx.strokeStyle = color;
    ctx.lineWidth = Math.max(1, Math.min(1.5, step));
    ctx.beginPath();
    ctx.moveTo(cx, high);
    ctx.lineTo(cx, low);
    ctx.stroke();
    ctx.fillStyle = color;
    ctx.fillRect(cx - body / 2, Math.min(open, close), body, Math.max(1, Math.abs(close - open)));
    ctx.globalAlpha = 0.24;
    ctx.fillRect(cx - body / 2, volumeTop + (1 - c.volume / maxVol) * volumeHeight, body, Math.max(1, c.volume / maxVol * volumeHeight));
    ctx.globalAlpha = 1;
  });
  const active = (m.signals || []).slice().reverse().find(s => s.status === 'ACTIVE');
  if (active) {
    for (const [value, color] of [[active.entry, '#b98218'], [active.stop, '#c9475c'], [active.target, '#16845e']]) {
      const yy = y(value);
      ctx.save();
      ctx.setLineDash([5, 4]);
      ctx.strokeStyle = color;
      ctx.beginPath();
      ctx.moveTo(L, yy);
      ctx.lineTo(w - R, yy);
      ctx.stroke();
      ctx.restore();
    }
  }
  ctx.fillStyle = '#68778a';
  ctx.textBaseline = 'alphabetic';
  ctx.fillText(new Date(candles[0].endMs).toLocaleDateString('tr-TR'), L, h - 8);
  ctx.fillText('Şimdi', w - 48, h - 8);
}

window.addEventListener('resize', () => {
  const chosen = state?.markets?.find(m => m.coin === selected);
  if (chosen) renderFallbackChart(chosen);
});
refresh();
setInterval(refresh, 5000);
