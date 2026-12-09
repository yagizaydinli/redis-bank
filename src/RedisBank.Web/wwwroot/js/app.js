// Redis Bank — karşılaştırma panosu
// Bu dosya yalnızca arayüzü çizer; tüm iş mantığı sunucudadır (src/RedisBank.Web/Scenarios).

const $ = (selector) => document.querySelector(selector);
const $$ = (selector) => [...document.querySelectorAll(selector)];

const tl = new Intl.NumberFormat('tr-TR', { style: 'currency', currency: 'TRY' });
const num = new Intl.NumberFormat('tr-TR');
const money = (kurus) => tl.format(kurus / 100);

const escapeHtml = (text) => String(text ?? '')
  .replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;').replaceAll('"', '&quot;');

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** fetch sarmalayıcı: JSON gönderir, JSON okur, HTTP durum kodunu da döndürür. */
async function api(method, url, body, headers = {}) {
  const response = await fetch(url, {
    method,
    headers: { 'Content-Type': 'application/json', ...headers },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const data = await response.json().catch(() => ({}));
  return { status: response.status, ok: response.ok, data };
}

/** Uzun süren işlemlerde butonu kilitler, hata olursa ilgili kutuda gösterir. */
async function busy(button, action, errorTarget) {
  button.disabled = true;
  const label = button.textContent;
  button.textContent = 'Çalışıyor…';
  try {
    await action();
  } catch (error) {
    if (errorTarget) {
      errorTarget.innerHTML = `<div class="error-box">${escapeHtml(error.message)}</div>`;
    }
    console.error(error);
  } finally {
    button.disabled = false;
    button.textContent = label;
    refreshStatus();
  }
}

function ensureOk(result) {
  if (!result.ok && result.status !== 409) {
    throw new Error(result.data?.error ?? `Sunucu hatası (HTTP ${result.status})`);
  }
  return result;
}

/** Sunucunun döndürdüğü iz kaydını konsol görünümünde çizer. */
function renderTrace(target, trace) {
  if (!trace) { target.innerHTML = ''; return; }
  const rows = trace.entries.map((entry) => `
    <li>
      <span class="kind ${entry.kind}">${entry.kind}</span>
      <span class="text">${escapeHtml(entry.text)}${entry.result ? ` <span class="result">→ ${escapeHtml(entry.result)}</span>` : ''}</span>
      <span class="ms">${entry.elapsedMs != null ? `${entry.elapsedMs.toFixed(2)} ms` : ''}</span>
    </li>`);
  if (trace.dropped > 0) {
    rows.push(`<li><span class="dropped">… ${num.format(trace.dropped)} satır daha (okunabilirlik için gizlendi)</span></li>`);
  }
  target.innerHTML = rows.join('');
}

// ---------------------------------------------------------------------------
// Üst bar: Redis durumu
// ---------------------------------------------------------------------------
async function refreshStatus() {
  try {
    const { data } = await api('GET', '/api/demo/status');
    const chip = $('#redis-status');
    if (data.redis?.connected) {
      chip.className = 'chip ok';
      chip.textContent = `Redis ${data.redis.version} · ${data.redis.endpoint} · ${num.format(data.redis.keyCount)} anahtar`;
    } else {
      chip.className = 'chip err';
      chip.textContent = "Redis bağlı değil (docker compose up -d redis)";
    }
    $('#db-status').textContent = `SQLite · ${num.format(data.transactionCount)} hareket`;
  } catch {
    $('#redis-status').className = 'chip err';
    $('#redis-status').textContent = 'Sunucuya ulaşılamıyor';
  }
}

$('#reset-all').addEventListener('click', (event) => busy(event.currentTarget, async () => {
  const { data } = await api('POST', '/api/demo/reset');
  $$('.trace').forEach((element) => { element.innerHTML = ''; });
  $$('.outcome, .attempts, .terminals, .source').forEach((element) => { element.innerHTML = ''; });
  $$('.metric .value').forEach((element) => { element.textContent = '—'; });
  alert(`Demo sıfırlandı. Redis'ten ${data.deletedKeys} anahtar silindi (SCAN + DEL).`);
}));

// ---------------------------------------------------------------------------
// Sekmeler
// ---------------------------------------------------------------------------
$$('.tab').forEach((tab) => tab.addEventListener('click', () => {
  $$('.tab').forEach((t) => t.classList.toggle('active', t === tab));
  $$('.panel').forEach((panel) => panel.classList.toggle('active', panel.id === `tab-${tab.dataset.tab}`));
}));

// ---------------------------------------------------------------------------
// SENARYO 1 — Önbellek
// ---------------------------------------------------------------------------
async function loadAccounts() {
  const { data } = await api('GET', '/api/demo/accounts');
  $('#cache-account').innerHTML = data
    .map((account) => `<option value="${escapeHtml(account.id)}">${escapeHtml(account.id)} · ${escapeHtml(account.owner)}</option>`)
    .join('');
}

$$('[data-cache-run]').forEach((button) => button.addEventListener('click', () => {
  const useRedis = button.dataset.cacheRun;
  busy(button, async () => {
    const accountId = $('#cache-account').value;
    const { data } = ensureOk(await api('GET', `/api/cache/summary/${encodeURIComponent(accountId)}?useRedis=${useRedis}`));
    $(`#cache-ms-${useRedis}`).textContent = `${data.elapsedMs.toFixed(2)} ms`;
    $(`#cache-source-${useRedis}`).textContent = `Veri kaynağı: ${data.source}`;
    renderTrace($(`#cache-trace-${useRedis}`), data.trace);
    renderSummary(data.summary);
  }, $(`#cache-source-${useRedis}`));
}));

$('#cache-deposit').addEventListener('click', (event) => busy(event.currentTarget, async () => {
  const accountId = $('#cache-account').value;
  const { data } = ensureOk(await api('POST', `/api/cache/summary/${encodeURIComponent(accountId)}/deposit`));
  $('#cache-source-true').textContent = "100 TL yatırıldı ve önbellek silindi. Redis'li butona tekrar basın: ilk istek yine veritabanına gidecek.";
  renderTrace($('#cache-trace-true'), data.trace);
}));

function renderSummary(summary) {
  const card = $('#cache-summary');
  card.hidden = false;
  const maxCategory = Math.max(...summary.categories.map((c) => c.expenseKurus), 1);
  const lastMonths = summary.months.slice(-6);
  const maxMonth = Math.max(...lastMonths.flatMap((m) => [m.incomeKurus, m.expenseKurus]), 1);

  card.innerHTML = `
    <div class="summary-head">
      <div><div class="muted">${escapeHtml(summary.accountId)} · ${escapeHtml(summary.owner)}</div><div class="big">${money(summary.balanceKurus)}</div></div>
      <div><div class="muted">Toplam hareket</div><div class="big">${num.format(summary.totalTransactionCount)}</div></div>
      <div class="muted">Hesaplanma: ${new Date(summary.generatedAtUtc).toLocaleTimeString('tr-TR')}</div>
    </div>
    <div class="compare">
      <div>
        <h3>Son 6 ay: gelir / gider</h3>
        <div class="bars">${lastMonths.map((m) => `
          <div class="bar-row"><span>${m.month} gelir</span><div class="bar-track"><div class="bar-fill" style="width:${(m.incomeKurus / maxMonth) * 100}%"></div></div><span class="num">${money(m.incomeKurus)}</span></div>
          <div class="bar-row"><span>${m.month} gider</span><div class="bar-track"><div class="bar-fill redis" style="width:${(m.expenseKurus / maxMonth) * 100}%"></div></div><span class="num">${money(m.expenseKurus)}</span></div>`).join('')}
        </div>
      </div>
      <div>
        <h3>Kategori bazında gider (36 ay)</h3>
        <div class="bars">${summary.categories.map((c) => `
          <div class="bar-row"><span>${escapeHtml(c.category)}</span><div class="bar-track"><div class="bar-fill muted" style="width:${(c.expenseKurus / maxCategory) * 100}%"></div></div><span class="num">${money(c.expenseKurus)}</span></div>`).join('')}
        </div>
      </div>
    </div>`;
}

$('#bench-run').addEventListener('click', (event) => busy(event.currentTarget, async () => {
  const body = { requests: Number($('#bench-requests').value), parallelism: Number($('#bench-parallel').value) };
  const target = $('#bench-result');
  target.innerHTML = '<p class="muted">Redis\'siz test çalışıyor…</p>';
  const without = ensureOk(await api('POST', '/api/cache/benchmark?useRedis=false', body)).data;
  target.innerHTML = '<p class="muted">Redis\'li test çalışıyor…</p>';
  const withRedis = ensureOk(await api('POST', '/api/cache/benchmark?useRedis=true', body)).data;
  renderBenchmark(without, withRedis);
}, $('#bench-result')));

function renderBenchmark(without, withRedis) {
  const metric = (title, key, unit, higherIsBetter) => {
    const max = Math.max(without[key], withRedis[key], 0.0001);
    const row = (label, value, css) => `
      <div class="bar-row"><span>${label}</span>
        <div class="bar-track"><div class="bar-fill ${css}" style="width:${Math.max((value / max) * 100, 0.5)}%"></div></div>
        <span class="num">${num.format(value)} ${unit}</span></div>`;
    return `<div class="bench-metric"><h4>${title} <span class="muted">(${higherIsBetter ? 'yüksek' : 'düşük'} olan iyi)</span></h4>
      ${row("Redis'siz", without[key], 'muted')}${row("Redis'li", withRedis[key], 'redis')}</div>`;
  };

  const speedup = without.averageMs / withRedis.averageMs;
  $('#bench-result').innerHTML = `
    <div class="bench-verdict">
      Redis'li akış ortalamada ${speedup.toFixed(1)} kat daha hızlı. ${num.format(without.requests)} isteğin
      Redis'siz akışta ${num.format(without.databaseLoads)} tanesi, Redis'li akışta yalnızca
      ${num.format(withRedis.databaseLoads)} tanesi veritabanına gitti.
    </div>
    ${metric('Saniyede işlenen istek', 'requestsPerSecond', 'istek/sn', true)}
    ${metric('Ortalama yanıt süresi', 'averageMs', 'ms', false)}
    ${metric('p95 yanıt süresi (isteklerin %95\'i bundan hızlı)', 'p95Ms', 'ms', false)}
    ${metric('Veritabanına giden istek', 'databaseLoads', 'sorgu', false)}`;
}

// ---------------------------------------------------------------------------
// SENARYO 2 — Idempotency
// ---------------------------------------------------------------------------
$$('[data-idem-run]').forEach((button) => button.addEventListener('click', () => {
  const useRedis = button.dataset.idemRun;
  const list = $(`#idem-attempts-${useRedis}`);
  const outcome = $(`#idem-outcome-${useRedis}`);

  busy(button, async () => {
    outcome.className = 'outcome';
    outcome.innerHTML = '';
    const before = ensureOk(await api('POST', '/api/idempotency/reset')).data;

    // Tüm tekrarlar AYNI anahtarı taşır: bu "aynı ödeme niyeti" demektir.
    const idempotencyKey = crypto.randomUUID();
    list.innerHTML = [1, 2, 3, 4, 5].map((n) => `<li id="idem-${useRedis}-${n}"><span>${n === 1 ? 'İlk istek' : `${n - 1}. tekrar`}</span><span class="tag warn">gönderiliyor…</span></li>`).join('');

    // 5 isteği 150 ms arayla başlat, hepsinin bitmesini bekle.
    const requests = [1, 2, 3, 4, 5].map(async (n) => {
      await sleep((n - 1) * 150);
      const result = await api('POST', `/api/idempotency/pay-bill?useRedis=${useRedis}`, undefined, { 'Idempotency-Key': idempotencyKey });
      const labels = {
        processed: ['good', 'İŞLENDİ · para çekildi'],
        replayed: ['warn', 'TEKRAR · aynı dekont döndü'],
        'in-progress': ['warn', '409 · ilk istek sürüyor'],
      };
      const [css, text] = labels[result.data.outcome] ?? ['bad', `HATA ${result.status}`];
      $(`#idem-${useRedis}-${n}`).querySelector('.tag').className = `tag ${css}`;
      $(`#idem-${useRedis}-${n}`).querySelector('.tag').textContent = text;
      return result;
    });
    const results = await Promise.all(requests);

    // İlk isteğin izini göster; Redis'li modda son isteğin izini de ekle (tekrarın nasıl yakalandığı görünsün).
    const first = results[0].data.trace;
    const last = results[4].data.trace;
    renderTrace($(`#idem-trace-${useRedis}`), useRedis === 'true'
      ? { entries: [...first.entries, { kind: 'info', text: '— 4. tekrar isteği —' }, ...last.entries], dropped: 0 }
      : first);

    const after = ensureOk(await api('GET', '/api/idempotency/state')).data;
    const charged = before.balanceKurus - after.balanceKurus;
    const processed = results.filter((r) => r.data.outcome === 'processed').length;
    const good = charged === 250_00;
    outcome.className = `outcome ${good ? 'good' : 'bad'}`;
    outcome.innerHTML = `
      <strong>${good ? 'Doğru: fatura bir kez ödendi' : `Hata: fatura ${processed} kez ödendi`}</strong>
      <div class="facts">
        <span>Başlangıç bakiyesi</span><span>${money(before.balanceKurus)}</span>
        <span>Son bakiye</span><span>${money(after.balanceKurus)}</span>
        <span>Hesaptan çıkan</span><span>${money(charged)}</span>
        <span>Olması gereken</span><span>${money(250_00)}</span>
      </div>`;
  }, outcome);
}));

// ---------------------------------------------------------------------------
// SENARYO 3 — Dağıtık kilit
// ---------------------------------------------------------------------------
$$('[data-lock-run]').forEach((button) => button.addEventListener('click', () => {
  const useRedis = button.dataset.lockRun;
  const outcome = $(`#lock-outcome-${useRedis}`);

  busy(button, async () => {
    const { data } = ensureOk(await api('POST', `/api/lock/race?useRedis=${useRedis}`, { terminals: 10, amountKurus: 300_00 }));

    $(`#lock-terminals-${useRedis}`).innerHTML = data.attempts.map((a) => `
      <div class="terminal ${a.approved ? 'good' : 'bad'}">
        <b>POS-${String(a.terminal).padStart(2, '0')}</b>
        ${a.approved ? '✓ onay' : '✗ red'}<br>
        <span class="muted">gördü: ${money(a.balanceSeenKurus)}</span>
        ${useRedis === 'true' ? `<br><span class="muted">bekledi: ${Math.round(a.lockWaitMs)} ms</span>` : ''}
      </div>`).join('');

    const good = data.bankLossKurus === 0;
    outcome.className = `outcome ${good ? 'good' : 'bad'}`;
    outcome.innerHTML = `
      <strong>${good ? `Doğru: ${data.approvedCount} çekim onaylandı, bakiye tutarlı` : `Hata: ${data.approvedCount} çekim onaylandı, banka ${money(data.bankLossKurus)} zarar etti`}</strong>
      <div class="facts">
        <span>Başlangıç bakiyesi</span><span>${money(data.initialBalanceKurus)}</span>
        <span>Ödenen nakit</span><span>${money(data.paidOutKurus)}</span>
        <span>Veritabanındaki son bakiye</span><span>${money(data.finalBalanceKurus)}</span>
        <span>Olması gereken bakiye</span><span>${money(data.expectedBalanceKurus)}</span>
      </div>`;
    renderTrace($(`#lock-trace-${useRedis}`), data.trace);
  }, outcome);
}));

// ---------------------------------------------------------------------------
// SENARYO 4 — OTP + hız sınırı
// ---------------------------------------------------------------------------
let otpPoll = null;

function startOtpPolling() {
  clearInterval(otpPoll);
  const tick = async () => {
    const { data } = await api('GET', '/api/otp/status');
    $('#otp-ttl').textContent = data.codeTtlSeconds != null
      ? `Kodun kalan ömrü (TTL): ${data.codeTtlSeconds} sn`
      : 'Kod yok ya da süresi doldu (Redis sildi)';
    $('#otp-attempts').textContent = data.lockSeconds != null
      ? `Kilitli · ${Math.floor(data.lockSeconds / 60)} dk ${data.lockSeconds % 60} sn`
      : `Deneme: ${data.attempts} / ${data.maxAttempts}`;
  };
  tick();
  otpPoll = setInterval(tick, 1000);
}

$('#otp-send').addEventListener('click', (event) => busy(event.currentTarget, async () => {
  const { data } = ensureOk(await api('POST', '/api/otp/send?useRedis=true'));
  $('#otp-sms').innerHTML = `<b>REDIS BANK</b><br>Giriş kodunuz: <b>${escapeHtml(data.code)}</b>. Kimseyle paylaşmayın.`;
  $('#otp-msg').textContent = '';
  $('#otp-input').value = '';
  startOtpPolling();
}));

$('#otp-verify').addEventListener('click', (event) => busy(event.currentTarget, async () => {
  const { data } = ensureOk(await api('POST', '/api/otp/verify?useRedis=true', { code: $('#otp-input').value }));
  const message = $('#otp-msg');
  message.className = `otp-msg ${data.result.success ? 'good' : 'bad'}`;
  message.textContent = data.result.success
    ? data.result.message
    : `${data.result.message}${data.result.locked ? '' : ` · kalan hak: ${data.result.remainingAttempts}`}`;
  renderTrace($('#otp-trace-true'), data.trace);
}));

$$('[data-otp-attack]').forEach((button) => button.addEventListener('click', () => {
  const useRedis = button.dataset.otpAttack;
  const outcome = $(`#otp-outcome-${useRedis}`);

  busy(button, async () => {
    const { data } = ensureOk(await api('POST', `/api/otp/attack?useRedis=${useRedis}`));
    const breached = data.found;
    outcome.className = `outcome ${breached ? 'bad' : 'good'}`;
    outcome.innerHTML = `
      <strong>${breached
        ? `Hesap ele geçirildi: kod ${data.foundCode}, ${num.format(data.attempts)} denemede bulundu`
        : 'Saldırı durduruldu: hesap güvende'}</strong>
      <div class="facts">
        <span>Gerçek kod</span><span>${data.realCode}</span>
        <span>Toplam deneme</span><span>${num.format(data.attempts)}</span>
        <span>Kilit nedeniyle reddedilen</span><span>${num.format(data.rejectedWhileLocked)}</span>
        <span>Doğru kod denendi ama reddedildi mi?</span><span>${data.correctCodeRejected ? 'Evet' : '—'}</span>
        <span>Süre</span><span>${num.format(data.elapsedMs)} ms</span>
      </div>`;
    renderTrace($(`#otp-trace-${useRedis}`), data.trace);
    if (useRedis === 'true') {
      $('#otp-sms').innerHTML = `<b>REDIS BANK</b><br>Giriş kodunuz: <b>${escapeHtml(data.realCode)}</b>. Kimseyle paylaşmayın.`;
      startOtpPolling();
    }
  }, outcome);
}));

// ---------------------------------------------------------------------------
refreshStatus();
loadAccounts();
setInterval(refreshStatus, 5000);
