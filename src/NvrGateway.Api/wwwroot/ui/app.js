'use strict';

(() => {
  const $ = id => document.getElementById(id);

  const EVENT_TYPES = [
    'ConnectionAccepted', 'DeviceOnline', 'DeviceDisconnected',
    'DeviceRecovered', 'AuthenticationFailed', 'ConnectionFailed', 'DeviceRemoved'
  ];

  const DAY_LABELS = ['周日', '周一', '周二', '周三', '周四', '周五', '周六'];

  const state = {
    token: null,
    username: null,
    instanceId: null,
    runtime: null,
    connections: [],
    selectedId: null,
    events: [],
    eventCursor: 0,
    oldestAvailable: 0,
    latestSequence: 0,
    channels: new Map(),
    dirty: new Set(),
    pending: new Map(),
    eventTimer: null,
    listTimer: null,
    trackTimer: null,
    inFlight: { list: false, events: false },
    lastListSignature: '',
    deleteConfirmAt: 0,
    captchaId: null,
    captchaUrl: null,
    view: 'ops',
    audit: { page: 1, pageSize: 50, totalCount: 0, items: [], loaded: false, inFlight: false },
    auditDirty: false,
    writeInFlight: false
  };

  const esc = value => String(value ?? '')
    .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;').replace(/'/g, '&#39;');

  const fmtTime = value => value
    ? new Date(value).toLocaleString('zh-CN', {
        hour12: false, month: '2-digit', day: '2-digit',
        hour: '2-digit', minute: '2-digit', second: '2-digit'
      })
    : '--';

  const stateClass = status => {
    if (status === 'Online') return 's-online';
    if (status === 'Connecting' || status === 'Accepted') return 's-info';
    if (status === 'Reconnecting') return 's-warn';
    if (status === 'Disconnecting') return 's-muted';
    return 's-danger';
  };

  const signalClass = signal => {
    if (signal === 'Normal') return 's-online';
    if (signal === 'NoVideo' || signal === 'VideoLoss' || signal === 'Offline') return 's-danger';
    if (signal === 'Disabled' || signal === 'Unknown') return 's-muted';
    return 's-warn';
  };

  const eventClass = type => {
    if (type === 'DeviceOnline' || type === 'DeviceRecovered') return 's-online';
    if (type === 'ConnectionAccepted') return 's-info';
    if (type === 'DeviceRemoved') return 's-muted';
    return 's-danger';
  };

  function showError(text) {
    $('errorBar').textContent = text;
    $('errorBar').classList.remove('hidden');
  }

  function clearError() {
    $('errorBar').classList.add('hidden');
    $('errorBar').textContent = '';
  }

  async function api(method, path, body, options = {}) {
    const headers = { Accept: 'application/json' };
    if (state.token) headers.Authorization = 'Bearer ' + state.token;
    if (body !== undefined) headers['Content-Type'] = 'application/json';

    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 10000);
    let response;
    try {
      response = await fetch(path, {
        method,
        headers,
        body: body !== undefined ? JSON.stringify(body) : undefined,
        signal: controller.signal
      });
    } catch (error) {
      showError('请求失败: ' + method + ' ' + path + ' (' + error.name + ')');
      return { ok: false, status: 0, data: null };
    } finally {
      clearTimeout(timeout);
    }

    const raw = await response.text();
    let data = null;
    try { data = raw ? JSON.parse(raw) : null; } catch { data = raw; }

    const instance = response.headers.get('X-Nvr-Instance-Id');
    if (instance && instance !== state.instanceId && state.instanceId !== null) {
      state.instanceId = instance;
      state.connections = [];
      state.events = [];
      state.channels.clear();
      state.eventCursor = 0;
      state.selectedId = null;
      state.audit = { page: 1, pageSize: state.audit.pageSize, totalCount: 0, items: [], loaded: false, inFlight: false };
      state.auditDirty = false;
      resetWriteResults();
      renderAudit('实例已变更，审计记录已清空，请重新查询');
      showError('检测到服务实例变更（可能已重启），旧会话与审计视图已清空，请重新提交设备。');
    } else if (instance) {
      state.instanceId = instance;
    }

    if (response.status === 401 && !options.allowUnauthorized) {
      state.token = null;
      state.username = null;
      $('userLabel').textContent = '';
      $('btnLogout').classList.add('hidden');
      $('loginOverlay').classList.remove('hidden');
      $('loginError').textContent = '会话已过期或失效，请重新登录。';
      stopTimers();
      loadCaptcha();
      return { ok: false, status: 401, data };
    }

    if (!response.ok) {
      const code = data && data.code ? data.code : 'HTTP_' + response.status;
      const message = data && data.message ? data.message : raw;
      if (!options.silentError) {
        showError(code + ': ' + message + (data && data.traceId ? '  [trace ' + data.traceId + ']' : ''));
      }
      return { ok: false, status: response.status, data };
    }

    if (!options.silentSuccess) clearError();
    return { ok: true, status: response.status, data };
  }

  function renderTop() {
    const r = state.runtime;
    $('chipInstance').textContent = r ? '实例 ' + String(r.instanceId).slice(0, 8) : '实例 --';
    $('chipInstance').title = r ? r.instanceId : '';
    $('chipMode').textContent = r ? (r.simulatorEnabled ? 'SIMULATOR' : 'VENDOR SDK') : '--';
    $('chipMode').className = 'meta-chip' + (r && r.simulatorEnabled ? ' sim' : '');
    $('chipCapacity').textContent = r
      ? state.connections.length + ' / ' + r.maxConnections
      : state.connections.length + ' / --';
    $('chipHealth').textContent = r ? '运行中' : '等待连接';
    $('userLabel').textContent = state.username || '';
  }

  function renderSidebar() {
    const search = $('searchInput').value.trim().toLowerCase();
    const filter = $('stateFilter').value;
    const counts = {};
    for (const c of state.connections) counts[c.status] = (counts[c.status] || 0) + 1;
    $('sideCount').textContent = state.connections.length;
    $('stateSummary').innerHTML = Object.entries(counts)
      .sort((a, b) => b[1] - a[1])
      .map(([k, v]) => '<span class="sum-chip">' + esc(k) + ' ' + v + '</span>').join('');

    const rows = state.connections.filter(c =>
      (!filter || c.status === filter) &&
      (!search || c.deviceId.toLowerCase().includes(search) ||
        (c.endpoint && c.endpoint.host.toLowerCase().includes(search))));

    $('deviceList').innerHTML = rows.length ? rows.map(c => `
      <div class="device-item ${c.deviceId === state.selectedId ? 'active' : ''}" data-device="${esc(c.deviceId)}">
        <span class="dot" style="background:var(--${c.status === 'Online' ? 'ok' : c.status === 'Connecting' || c.status === 'Accepted' ? 'accent' : c.status === 'Reconnecting' ? 'warn' : 'danger'})"></span>
        <div class="device-main">
          <div class="device-id">${esc(c.deviceId)}</div>
          <div class="device-sub">${esc(c.brand)} · ${esc(c.endpoint ? c.endpoint.host + ':' + c.endpoint.port : '')}</div>
        </div>
        <span class="device-state ${stateClass(c.status)}">${esc(c.status)}</span>
      </div>`).join('')
      : '<div class="empty-row">暂无匹配的连接</div>';
  }

  function renderEvents(tbody, events, options = {}) {
    const type = options.type || '';
    const device = options.device || '';
    const filtered = events.filter(e =>
      (!type || e.type === type) && (!device || e.deviceId === device));

    if (!filtered.length) {
      tbody.innerHTML = '<tr class="empty-row"><td colspan="' + (options.device ? 5 : 6) + '">暂无事件</td></tr>';
      return;
    }

    const recent = filtered.slice(-100).reverse();
    tbody.innerHTML = recent.map(e => (options.device ? `
      <tr>
        <td class="mono">${esc(fmtTime(e.occurredAt))}</td>
        <td class="mono">${esc(e.sequence)}</td>
        <td><span class="badge ${eventClass(e.type)}">${esc(e.type)}</span></td>
        <td>${esc(e.reason || '')}</td>
        <td class="mono">${esc(e.vendorCode || '')}</td>
      </tr>` : `
      <tr>
        <td class="mono">${esc(fmtTime(e.occurredAt))}</td>
        <td class="mono">${esc(e.sequence)}</td>
        <td class="mono">${esc(e.deviceId)}</td>
        <td><span class="badge ${eventClass(e.type)}">${esc(e.type)}</span></td>
        <td>${esc(e.reason || '')}</td>
        <td class="mono">${esc(e.vendorCode || '')}</td>
      </tr>`)).join('');
  }

  function renderOverview() {
    const counts = {};
    for (const c of state.connections) counts[c.status] = (counts[c.status] || 0) + 1;
    const cards = [
      ['活动会话', state.connections.length],
      ['Online', counts.Online || 0],
      ['重连中', counts.Reconnecting || 0],
      ['异常', (counts.Offline || 0) + (counts.AuthenticationFailed || 0) + (counts.Faulted || 0)],
      ['事件游标', state.latestSequence]
    ];
    $('statCards').innerHTML = cards.map(([label, value]) =>
      '<div class="stat-card"><div class="stat-label">' + label + '</div><div class="stat-value">' + value + '</div></div>'
    ).join('');

    $('overviewSeq').textContent = 'seq ' + state.oldestAvailable + ' .. ' + state.latestSequence;
    renderEvents($('overviewEvents'), state.events, { type: $('overviewEventType').value });
  }

  function renderDetail() {
    const id = state.selectedId;
    const c = state.connections.find(item => item.deviceId === id);
    const ops = state.view === 'ops';
    if (!c) {
      state.selectedId = null;
      $('detailPane').classList.add('hidden');
      if (ops) $('overviewPane').classList.remove('hidden');
      renderOverview();
      return;
    }
    if (ops) {
      $('overviewPane').classList.add('hidden');
      $('detailPane').classList.remove('hidden');
    }

    $('detailDeviceId').textContent = c.deviceId;
    $('detailState').textContent = c.status;
    $('detailState').className = 'badge ' + stateClass(c.status);
    $('detailEndpoint').textContent = c.brand + ' · ' + c.endpoint.host + ':' + c.endpoint.port;

    const err = c.lastError;
    $('detailError').classList.toggle('hidden', !err);
    if (err) $('detailError').textContent = err.code + ': ' + err.message + (err.vendorCode ? '  [厂商 ' + err.vendorCode + ']' : '');

    const p = c.channelPolling || {};
    $('detailFacts').innerHTML = [
      ['实例 ID', c.instanceId],
      ['状态变更', fmtTime(c.stateChangedAt)],
      ['最近在线', fmtTime(c.lastOnlineAt)],
      ['重试次数', c.retryCount],
      ['轮询状态', p.enabled ? '已启用' : '已关闭'],
      ['轮询间隔', (p.intervalSeconds ?? 60) + ' s']
    ].map(([k, v]) => '<dt>' + esc(k) + '</dt><dd>' + esc(v) + '</dd>').join('');

    $('pollEnabled').checked = !!p.enabled;
    $('pollInterval').value = p.intervalSeconds ?? 60;
    $('pollStale').value = p.staleAfterSeconds ?? 120;
    $('pollHint').textContent = '最小间隔由服务端配置控制；关闭后保留最近快照并标记为过期。';

    const snap = state.channels.get(id);
    if (snap) {
      $('channelMeta').textContent = snap.refreshStatus + ' · ' +
        (snap.isStale ? '已过期' : '新鲜') + ' · ' +
        (snap.lastRefreshedAt ? fmtTime(snap.lastRefreshedAt) : '从未刷新') +
        ' · ' + snap.channelCount + ' 路';
      $('channelRows').innerHTML = snap.channels && snap.channels.length ? snap.channels.map(ch => `
        <tr>
          <td class="mono">${esc(ch.channelNo)}</td>
          <td>${esc(ch.name || '')}</td>
          <td>${ch.online === null ? '未知' : ch.online ? '是' : '否'}</td>
          <td><span class="sig ${signalClass(ch.signalStatus)}">${esc(ch.signalStatus)}</span></td>
          <td class="mono">${esc(ch.vendorStatus || '')}</td>
          <td class="mono">${esc(fmtTime(ch.observedAt))}</td>
        </tr>`).join('')
        : '<tr class="empty-row"><td colspan="6">暂无通道快照，点击「刷新通道」获取</td></tr>';
    } else {
      $('channelMeta').textContent = '未加载';
      $('channelRows').innerHTML = '<tr class="empty-row"><td colspan="6">等待加载通道快照</td></tr>';
    }

    $('deviceSeq').textContent = 'seq ' + state.oldestAvailable + ' .. ' + state.latestSequence;
    renderEvents($('deviceEvents'), state.events, { device: id });
  }

  function renderAll() {
    renderTop();
    renderSidebar();
    renderOverview();
    renderDetail();
  }

  function selectDevice(id) {
    state.selectedId = id;
    state.dirty.delete(id);
    state.deleteConfirmAt = 0;
    $('btnDelete').textContent = '删除';
    renderSidebar();
    renderDetail();
    if (id) loadChannels(id);
  }

  async function loadRuntime() {
    const res = await api('GET', '/api/v1/runtime');
    if (res.ok) {
      state.runtime = res.data;
      renderTop();
    }
  }

  async function pollList() {
    if (state.inFlight.list) return;
    state.inFlight.list = true;
    try {
      const res = await api('GET', '/api/v1/connections');
      if (!res.ok) return;
      const list = Array.isArray(res.data) ? res.data : [];
      const signature = JSON.stringify(list);
      if (signature !== state.lastListSignature) {
        state.lastListSignature = signature;
        state.connections = list;
        renderTop();
        renderSidebar();
        if (state.selectedId) renderDetail();
        else renderOverview();
      }
      if (state.dirty.size && state.selectedId && state.dirty.has(state.selectedId)) {
        state.dirty.delete(state.selectedId);
        loadChannels(state.selectedId);
      }
      state.dirty.clear();
    } finally {
      state.inFlight.list = false;
    }
  }

  async function pollEvents() {
    if (state.inFlight.events) return;
    state.inFlight.events = true;
    try {
      const res = await api('GET', '/api/v1/events?afterSequence=' + state.eventCursor + '&limit=100');
      if (!res.ok || !res.data) return;
      const data = res.data;
      state.oldestAvailable = data.oldestAvailableSequence;
      state.latestSequence = data.latestSequence;
      const incoming = data.events || [];
      if (incoming.length) {
        const known = new Set(state.events.map(e => e.sequence));
        for (const e of incoming) {
          if (!known.has(e.sequence)) {
            state.events.push(e);
            state.dirty.add(e.deviceId);
            if (!state.connections.some(c => c.deviceId === e.deviceId)) {
              pollList();
            }
          }
        }
        state.events = state.events.filter(e => e.sequence >= state.oldestAvailable).slice(-500);
        state.eventCursor = Math.max(state.eventCursor, data.latestSequence);
        renderOverview();
        renderDetail();
      }
    } finally {
      state.inFlight.events = false;
    }
  }

  async function loadChannels(id) {
    const res = await api('GET', '/api/v1/connections/' + encodeURIComponent(id) + '/channels');
    if (res.ok) {
      state.channels.set(id, res.data);
      if (state.selectedId === id) renderDetail();
    }
  }

  function trackDevice(id, attempts = 10) {
    state.pending.set(id, { attempts });
    if (!state.trackTimer) {
      state.trackTimer = setInterval(trackPending, 300);
    }
  }

  async function trackPending() {
    if (!state.pending.size) {
      clearInterval(state.trackTimer);
      state.trackTimer = null;
      return;
    }
    for (const [id, entry] of [...state.pending]) {
      const res = await api('GET', '/api/v1/connections/' + encodeURIComponent(id), undefined, { silentError: true });
      if (!res.ok) {
        if (res.status === 404) state.pending.delete(id);
        continue;
      }
      const c = res.data;
      const idx = state.connections.findIndex(item => item.deviceId === id);
      if (idx >= 0) state.connections[idx] = c;
      else state.connections.push(c);
      state.connections.sort((a, b) => a.deviceId.localeCompare(b.deviceId));
      state.lastListSignature = '';
      renderSidebar();
      if (state.selectedId === id) renderDetail();

      entry.attempts--;
      const settled = ['Online', 'AuthenticationFailed', 'Offline', 'Faulted'].includes(c.status);
      if (settled || entry.attempts <= 0) {
        state.pending.delete(id);
        if (c.status === 'Online' && state.selectedId === id) loadChannels(id);
      }
    }
    pollEvents();
  }

  function startTimers() {
    stopTimers();
    state.eventTimer = setInterval(pollEvents, 1000);
    state.listTimer = setInterval(pollList, 5000);
  }

  function stopTimers() {
    clearInterval(state.eventTimer);
    clearInterval(state.listTimer);
    state.eventTimer = null;
    state.listTimer = null;
  }

  async function refreshAll() {
    await Promise.all([loadRuntime(), pollList(), pollEvents()]);
    if (state.selectedId) loadChannels(state.selectedId);
    if (state.view === 'audit') loadAudit(state.audit.loaded ? state.audit.page : 1);
  }

  async function loadCaptcha() {
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 10000);
    try {
      const res = await fetch('/api/v1/auth/captcha', {
        signal: controller.signal,
        cache: 'no-store'
      });
      if (!res.ok) {
        const text = await res.text();
        let data = null;
        try { data = JSON.parse(text); } catch { data = null; }
        $('loginError').textContent = res.status === 503
          ? '未启用会话登录：请配置 NvrGateway:AdminUsername 与 NvrGateway:AdminPassword。'
          : (data && data.message ? data.message : '获取验证码失败');
        return;
      }
      const id = res.headers.get('X-Nvr-Captcha-Id');
      const blob = await res.blob();
      if (state.captchaUrl) URL.revokeObjectURL(state.captchaUrl);
      state.captchaUrl = URL.createObjectURL(blob);
      state.captchaId = id;
      $('captchaImage').src = state.captchaUrl;
      $('captchaCode').value = '';
    } catch (error) {
      $('loginError').textContent = '获取验证码失败: ' + error.name;
    } finally {
      clearTimeout(timeout);
    }
  }

  async function doLogin(event) {
    event.preventDefault();
    const user = $('loginUser').value;
    const pass = $('loginPassword').value;
    const code = $('captchaCode').value.trim();
    $('loginError').textContent = '';
    const res = await api('POST', '/api/v1/auth/login', {
      username: user,
      password: pass,
      captchaId: state.captchaId,
      captchaCode: code
    }, { allowUnauthorized: true, silentError: true });
    $('loginPassword').value = '';
    if (!res.ok) {
      const msg = res.data && res.data.message ? res.data.message : '登录失败';
      $('loginError').textContent = res.status === 503
        ? '未启用会话登录：请配置 NvrGateway:AdminUsername 与 NvrGateway:AdminPassword。'
        : msg;
      await loadCaptcha();
      return;
    }
    state.token = res.data.token;
    state.username = res.data.username;
    $('loginOverlay').classList.add('hidden');
    $('btnLogout').classList.remove('hidden');
    $('userLabel').textContent = state.username;
    await refreshAll();
    startTimers();
  }

  async function doLogout() {
    await api('POST', '/api/v1/auth/logout', undefined, { silentError: true });
    state.token = null;
    state.username = null;
    state.connections = [];
    state.events = [];
    state.channels.clear();
    state.selectedId = null;
    state.lastListSignature = '';
    state.audit = { page: 1, pageSize: 50, totalCount: 0, items: [], loaded: false, inFlight: false };
    state.auditDirty = false;
    state.writeInFlight = false;
    stopTimers();
    clearWriteCredentials();
    resetWriteResults();
    setWriteBusy(false);
    resetAuditFilters();
    setView('ops');
    renderAudit('已退出登录，审计视图已清空');
    $('loginOverlay').classList.remove('hidden');
    $('loginError').textContent = '';
    $('userLabel').textContent = '';
    $('btnLogout').classList.add('hidden');
    renderAll();
    loadCaptcha();
  }

  function openCreate() {
    $('createError').textContent = '';
    $('createOverlay').classList.remove('hidden');
    $('fDeviceId').focus();
  }

  function closeCreate() {
    $('fPassword').value = '';
    $('fWebhookSecret').value = '';
    $('createOverlay').classList.add('hidden');
  }

  async function doCreate(event) {
    event.preventDefault();
    const body = {
      deviceId: $('fDeviceId').value.trim(),
      brand: $('fBrand').value,
      host: $('fHost').value.trim(),
      port: Number($('fPort').value),
      username: $('fUsername').value,
      password: $('fPassword').value,
      channelPolling: {
        enabled: $('fPollingEnabled').checked,
        intervalSeconds: Number($('fPollingInterval').value),
        staleAfterSeconds: Number($('fPollingStale').value)
      }
    };

    if ($('fWebhookEnabled').checked) {
      const types = [...document.querySelectorAll('input[name="whEvent"]:checked')].map(el => el.value);
      body.webhook = {
        url: $('fWebhookUrl').value.trim(),
        eventTypes: types.length ? types : null
      };
      if ($('fWebhookSecret').value) body.webhook.secret = $('fWebhookSecret').value;
    }

    const res = await api('POST', '/api/v1/connections', body, { silentError: true });
    $('fPassword').value = '';
    $('fWebhookSecret').value = '';
    if (!res.ok) {
      const msg = res.data && res.data.message ? res.data.message : '创建失败';
      $('createError').textContent = (res.data && res.data.code ? res.data.code : 'HTTP_' + res.status) + ': ' + msg;
      return;
    }
    closeCreate();
    selectDevice(body.deviceId);
    trackDevice(body.deviceId);
    pollEvents();
  }

  async function doDelete() {
    const id = state.selectedId;
    if (!id) return;
    const btn = $('btnDelete');
    const now = Date.now();
    if (now - state.deleteConfirmAt > 10000) {
      state.deleteConfirmAt = now;
      btn.textContent = '确认删除?';
      setTimeout(() => {
        if (Date.now() - state.deleteConfirmAt >= 10000) btn.textContent = '删除';
      }, 10100);
      return;
    }
    state.deleteConfirmAt = 0;
    btn.textContent = '删除';
    const res = await api('DELETE', '/api/v1/connections/' + encodeURIComponent(id));
    if (res.ok) {
      state.pending.delete(id);
      state.channels.delete(id);
      state.selectedId = null;
      await Promise.all([pollList(), pollEvents(), loadRuntime()]);
      renderAll();
    }
  }

  async function doReconnect() {
    const id = state.selectedId;
    if (!id) return;
    const res = await api('POST', '/api/v1/connections/' + encodeURIComponent(id) + '/reconnect');
    if (res.ok) {
      trackDevice(id);
      pollEvents();
    }
  }

  async function doRefreshChannels() {
    const id = state.selectedId;
    if (!id) return;
    const res = await api('POST', '/api/v1/connections/' + encodeURIComponent(id) + '/channels/refresh');
    if (res.ok) {
      state.channels.set(id, res.data);
      renderDetail();
    }
  }

  async function doSavePolling() {
    const id = state.selectedId;
    if (!id) return;
    const body = {
      enabled: $('pollEnabled').checked,
      intervalSeconds: Number($('pollInterval').value),
      staleAfterSeconds: Number($('pollStale').value)
    };
    const res = await api('PUT', '/api/v1/connections/' + encodeURIComponent(id) + '/channel-polling', body);
    if (res.ok) {
      const idx = state.connections.findIndex(c => c.deviceId === id);
      if (idx >= 0) state.connections[idx] = res.data;
      state.lastListSignature = '';
      renderSidebar();
      renderDetail();
    }
  }

  function resetWriteResults() {
    for (const id of ['cfgNameResult', 'cfgTimeResult', 'cfgRecordResult']) {
      const el = $(id);
      if (el) { el.textContent = ''; el.className = 'write-result'; }
    }
  }

  function setLocalError(id, message) {
    const el = $(id);
    el.className = 'write-result fail';
    el.textContent = '本地校验未通过：' + message;
  }

  function setWriteResult(id, ok, status, errorId, errorMsg) {
    const el = $(id);
    el.className = 'write-result ' + (ok ? 'ok' : 'fail');
    if (ok) {
      el.textContent = '成功：errorId=0' + (status ? '，HTTP ' + status : '');
      return;
    }
    el.textContent = '失败：errorId=' + errorId + (status ? '，HTTP ' + status : '') +
      (errorMsg ? ' · ' + errorMsg : '');
  }

  function setWriteBusy(busy) {
    $('btnSubmitName').disabled = busy;
    $('btnSubmitTime').disabled = busy;
    $('btnSubmitRecord').disabled = busy;
  }

  function clearWriteCredentials() {
    $('cfgDevPwd').value = '';
    $('cfgApiKey').value = '';
  }

  function buildDevInfo() {
    const devIp = $('cfgDevIp').value.trim();
    const devPort = Number($('cfgDevPort').value);
    const devUser = $('cfgDevUser').value.trim();
    const devPwd = $('cfgDevPwd').value;
    if (!devIp) return { error: '请填写设备 IP / 主机（devIp）' };
    if (!Number.isInteger(devPort) || devPort < 1 || devPort > 65535) {
      return { error: 'devPort 必须为 1–65535 的整数' };
    }
    if (!devUser) return { error: '请填写设备用户名（devUser）' };
    if (!devPwd) return { error: '请填写设备密码（devPwd）' };
    return {
      devInfo: {
        devType: Number($('cfgDevType').value),
        devIp,
        devPort,
        devUser,
        devPwd
      }
    };
  }

  async function compatWrite(cmdType, body) {
    const headers = { Accept: 'application/json', 'Content-Type': 'application/json' };
    const apiKey = $('cfgApiKey').value.trim();
    if (apiKey) headers['X-Api-Key'] = apiKey;
    else if (state.token) headers.Authorization = 'Bearer ' + state.token;

    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 30000);
    let response;
    try {
      response = await fetch('/itos/v2/ConfigProxy?cmdType=' + encodeURIComponent(cmdType), {
        method: 'POST',
        headers,
        body: JSON.stringify(body),
        signal: controller.signal
      });
    } catch (error) {
      return {
        ok: false,
        status: 0,
        errorId: -1,
        errorMsg: error.name === 'AbortError' ? '请求超时' : '请求失败: ' + error.name
      };
    } finally {
      clearTimeout(timeout);
    }

    const raw = await response.text();
    let data = null;
    try { data = raw ? JSON.parse(raw) : null; } catch { data = null; }
    const errorId = data && typeof data.errorId === 'number'
      ? data.errorId
      : (response.ok ? 0 : response.status);
    const errorMsg = data && data.errorMsg
      ? String(data.errorMsg)
      : (raw || ('HTTP ' + response.status));
    if (!response.ok) {
      return { ok: false, status: response.status, errorId, errorMsg };
    }
    if (errorId !== 0) {
      return { ok: false, status: response.status, errorId, errorMsg };
    }
    return { ok: true, status: response.status, errorId: 0, errorMsg: '' };
  }

  async function runWrite(resultId, cmdType, body) {
    if (state.writeInFlight) return;
    state.writeInFlight = true;
    setWriteBusy(true);
    try {
      const res = await compatWrite(cmdType, body);
      setWriteResult(resultId, res.ok, res.status, res.errorId, res.errorMsg);
      if (res.ok) state.auditDirty = true;
      return res;
    } finally {
      clearWriteCredentials();
      state.writeInFlight = false;
      setWriteBusy(false);
    }
  }

  async function submitChannelName() {
    const resultId = 'cfgNameResult';
    if (state.writeInFlight) return;
    const dev = buildDevInfo();
    if (dev.error) { setLocalError(resultId, dev.error); return; }
    const chnNo = Number($('cfgNameChnNo').value);
    if (!Number.isInteger(chnNo) || chnNo <= 0) {
      setLocalError(resultId, 'chnNo 必须为正整数');
      return;
    }
    const chnName = $('cfgNameValue').value.trim();
    if (!chnName) {
      setLocalError(resultId, 'chnName 不能为空');
      return;
    }
    await runWrite(resultId, 'SetChannelNameRequest', {
      devInfo: dev.devInfo,
      chnNo,
      streamId: $('cfgNameStreamId').value.trim() || null,
      chnName
    });
  }

  async function submitAdjustTime() {
    const resultId = 'cfgTimeResult';
    if (state.writeInFlight) return;
    const dev = buildDevInfo();
    if (dev.error) { setLocalError(resultId, dev.error); return; }
    await runWrite(resultId, 'AdjustTimeRequest', { devInfo: dev.devInfo });
  }

  function initRecordControls() {
    $('recordAllDayGrid').innerHTML = DAY_LABELS.map((label, day) =>
      '<label class="check-line"><input type="checkbox" id="cfgAllDay' + day + '" data-day="' + day + '"> ' + label + ' (' + day + ')</label>'
    ).join('');
  }

  function syncSchedEmptyNote() {
    const wrap = $('recordSchedRows');
    if (!wrap.querySelector('.sched-row') && !wrap.querySelector('.empty-note')) {
      const note = document.createElement('div');
      note.className = 'empty-note muted';
      note.textContent = '暂无分段；同一天最多 8 段，全天录像优先。';
      wrap.appendChild(note);
    }
  }

  function addScheduleRow(day = 0, start = '00:00', stop = '24:00') {
    const wrap = $('recordSchedRows');
    const empty = wrap.querySelector('.empty-note');
    if (empty) empty.remove();
    const row = document.createElement('div');
    row.className = 'sched-row';
    const options = DAY_LABELS.map((label, index) =>
      '<option value="' + index + '"' + (index === day ? ' selected' : '') + '>' + label + ' (' + index + ')</option>'
    ).join('');
    row.innerHTML =
      '<select class="sched-day" aria-label="dayOfWeek">' + options + '</select>' +
      '<input class="sched-start" type="text" value="' + esc(start) + '" placeholder="HH:MM" maxlength="5" aria-label="开始时间">' +
      '<span class="muted">至</span>' +
      '<input class="sched-stop" type="text" value="' + esc(stop) + '" placeholder="HH:MM" maxlength="5" aria-label="结束时间">' +
      '<button type="button" class="btn btn-ghost btn-sm sched-remove">移除</button>';
    wrap.appendChild(row);
  }

  function collectRecordPlan() {
    const recordAllDayList = DAY_LABELS.map((_, day) => ({
      dayOfWeek: day,
      recordAllDay: $('cfgAllDay' + day).checked ? 1 : 0
    }));
    const rows = [...$('recordSchedRows').querySelectorAll('.sched-row')];
    const recordSchedList = [];
    for (let i = 0; i < rows.length; i++) {
      const row = rows[i];
      const dayOfWeek = Number(row.querySelector('.sched-day').value);
      const startTime = row.querySelector('.sched-start').value.trim();
      const stopTime = row.querySelector('.sched-stop').value.trim();
      if (!startTime || !stopTime) {
        return { error: '第 ' + (i + 1) + ' 条分段缺少开始或结束时间' };
      }
      if (!/^(?:[01]\d|2[0-3]):[0-5]\d$/.test(startTime)) {
        return { error: '第 ' + (i + 1) + ' 条分段 startTime 必须为 HH:MM（00:00–23:59）' };
      }
      if (!/^(?:(?:[01]\d|2[0-3]):[0-5]\d|24:00)$/.test(stopTime)) {
        return { error: '第 ' + (i + 1) + ' 条分段 stopTime 必须为 HH:MM（00:00–24:00）' };
      }
      recordSchedList.push({ dayOfWeek, startTime, stopTime });
    }
    return { recordAllDayList, recordSchedList };
  }

  async function submitRecordSchedule() {
    const resultId = 'cfgRecordResult';
    if (state.writeInFlight) return;
    const dev = buildDevInfo();
    if (dev.error) { setLocalError(resultId, dev.error); return; }
    const chnNo = Number($('cfgRecChnNo').value);
    if (!Number.isInteger(chnNo) || chnNo <= 0) {
      setLocalError(resultId, 'chnNo 必须为正整数');
      return;
    }
    const plan = collectRecordPlan();
    if (plan.error) { setLocalError(resultId, plan.error); return; }
    await runWrite(resultId, 'ConfigRecordSched', {
      devInfo: dev.devInfo,
      chnNo,
      streamId: $('cfgRecStreamId').value.trim() || null,
      record: Number($('cfgRecEnabled').value),
      recordAllDayList: plan.recordAllDayList,
      recordSchedList: plan.recordSchedList
    });
  }

  function setView(view) {
    state.view = view;
    const ops = view === 'ops';
    $('layout').classList.toggle('wide', !ops);
    $('sidebar').classList.toggle('hidden', !ops);
    $('configPane').classList.toggle('hidden', view !== 'config');
    $('auditPane').classList.toggle('hidden', view !== 'audit');
    for (const id of ['btnNavOps', 'btnNavConfig', 'btnNavAudit']) {
      $(id).classList.toggle('active', $(id).dataset.view === view);
    }
    if (ops) {
      renderDetail();
      return;
    }
    $('overviewPane').classList.add('hidden');
    $('detailPane').classList.add('hidden');
    if (view === 'audit') {
      loadAudit(state.audit.loaded ? state.audit.page : 1);
    }
  }

  function renderAudit(message) {
    const audit = state.audit;
    const totalPages = Math.max(1, Math.ceil(audit.totalCount / Math.max(1, audit.pageSize)));
    $('auditMeta').textContent = audit.loaded
      ? '共 ' + audit.totalCount + ' 条 · 第 ' + audit.page + ' / ' + totalPages + ' 页 · 每页 ' + audit.pageSize + ' 条'
      : '尚未查询';
    $('auditPageInfo').textContent = '第 ' + audit.page + ' / ' + totalPages + ' 页';
    $('btnAuditPrev').disabled = !audit.loaded || audit.page <= 1;
    $('btnAuditNext').disabled = !audit.loaded || audit.page >= totalPages;

    if (message) {
      $('auditRows').innerHTML = '<tr class="empty-row"><td colspan="13">' + esc(message) + '</td></tr>';
      return;
    }
    if (!audit.loaded) {
      $('auditRows').innerHTML = '<tr class="empty-row"><td colspan="13">点击「查询」加载审计记录</td></tr>';
      return;
    }
    if (!audit.items.length) {
      $('auditRows').innerHTML = '<tr class="empty-row"><td colspan="13">暂无审计记录</td></tr>';
      return;
    }
    $('auditRows').innerHTML = audit.items.map(item => {
      const result = item.errorId === 0
        ? '<span class="badge s-online">成功</span>'
        : '<span class="badge s-danger">失败 ' + esc(item.errorId) + '</span>';
      const traceId = String(item.traceId || '');
      const traceShort = traceId.length > 14 ? traceId.slice(0, 14) + '…' : traceId;
      return '<tr>' +
        '<td class="mono">' + esc(fmtTime(item.occurredAt)) + '</td>' +
        '<td class="mono">' + esc(item.sequence) + '</td>' +
        '<td class="mono">' + esc(item.cmdType) + '</td>' +
        '<td class="mono">' + esc(item.actor) + '</td>' +
        '<td class="mono" title="devType ' + esc(item.devType) + '">' + esc(item.devIp || '--') + ':' + esc(item.devPort) + ' <span class="muted">#' + esc(item.devType) + '</span></td>' +
        '<td class="mono">' + esc(item.channelNo == null ? '--' : item.channelNo) + '</td>' +
        '<td>' + result + '</td>' +
        '<td class="wrap">' + esc(item.errorMsg || '') + '</td>' +
        '<td class="mono">' + esc(item.vendorCode || '') + '</td>' +
        '<td class="mono">' + esc(item.httpStatus) + '</td>' +
        '<td class="mono">' + esc(item.durationMs) + '</td>' +
        '<td class="wrap">' + esc(item.actionSummary || '') + '</td>' +
        '<td class="mono" title="' + esc(traceId) + '">' + esc(traceShort) + '</td>' +
        '</tr>';
    }).join('');
  }

  async function loadAudit(page) {
    if (state.audit.inFlight) return;
    state.audit.inFlight = true;
    const targetPage = Math.max(1, page || state.audit.page || 1);
    const params = new URLSearchParams();
    params.set('page', String(targetPage));
    params.set('pageSize', String(state.audit.pageSize || 50));

    const cmdType = $('auditCmdType').value;
    if (cmdType) params.set('cmdType', cmdType);
    const devIp = $('auditDevIp').value.trim();
    if (devIp) params.set('devIp', devIp);
    const devType = $('auditDevType').value.trim();
    if (devType !== '' && Number.isFinite(Number(devType))) params.set('devType', devType);
    const devPort = $('auditDevPort').value.trim();
    if (devPort !== '' && Number.isFinite(Number(devPort))) params.set('devPort', devPort);
    const from = $('auditFrom').value;
    if (from) params.set('from', new Date(from).toISOString());
    const to = $('auditTo').value;
    if (to) params.set('to', new Date(to).toISOString());

    try {
      const res = await api('GET', '/api/v1/audit-logs?' + params.toString());
      if (!res.ok || !res.data) {
        renderAudit('审计日志加载失败');
        return;
      }
      const data = res.data;
      state.audit.page = data.page || targetPage;
      state.audit.pageSize = data.pageSize || state.audit.pageSize;
      state.audit.totalCount = data.totalCount || 0;
      state.audit.items = Array.isArray(data.items) ? data.items : [];
      state.audit.loaded = true;
      state.auditDirty = false;
      renderAudit();
    } finally {
      state.audit.inFlight = false;
    }
  }

  function resetAuditFilters() {
    $('auditCmdType').value = '';
    $('auditDevIp').value = '';
    $('auditDevType').value = '';
    $('auditDevPort').value = '';
    $('auditFrom').value = '';
    $('auditTo').value = '';
    $('auditPageSize').value = '50';
    state.audit.pageSize = 50;
  }

  function initEventTypeOptions() {
    const html = EVENT_TYPES.map(t => '<option value="' + t + '">' + t + '</option>').join('');
    $('overviewEventType').insertAdjacentHTML('beforeend', html);
  }

  function bind() {
    $('loginForm').addEventListener('submit', doLogin);
    $('btnCaptchaRefresh').addEventListener('click', loadCaptcha);
    $('captchaImage').addEventListener('click', loadCaptcha);
    $('btnLogout').addEventListener('click', doLogout);
    $('btnRefreshAll').addEventListener('click', refreshAll);
    $('btnNew').addEventListener('click', openCreate);
    $('btnNewFromOverview').addEventListener('click', openCreate);
    $('btnCloseCreate').addEventListener('click', closeCreate);
    $('btnCancelCreate').addEventListener('click', closeCreate);
    $('createForm').addEventListener('submit', doCreate);

    $('deviceList').addEventListener('click', event => {
      const item = event.target.closest('.device-item');
      if (item) selectDevice(item.dataset.device);
    });
    $('searchInput').addEventListener('input', renderSidebar);
    $('stateFilter').addEventListener('change', renderSidebar);
    $('overviewEventType').addEventListener('change', renderOverview);

    $('btnDelete').addEventListener('click', doDelete);
    $('btnReconnect').addEventListener('click', doReconnect);
    $('btnRefreshChannels').addEventListener('click', doRefreshChannels);
    $('btnSavePolling').addEventListener('click', doSavePolling);

    for (const id of ['btnNavOps', 'btnNavConfig', 'btnNavAudit']) {
      $(id).addEventListener('click', () => setView($(id).dataset.view));
    }
    $('btnConfigToAudit').addEventListener('click', () => setView('audit'));
    $('btnSubmitName').addEventListener('click', submitChannelName);
    $('btnSubmitTime').addEventListener('click', submitAdjustTime);
    $('btnSubmitRecord').addEventListener('click', submitRecordSchedule);
    $('btnAddSegment').addEventListener('click', () => addScheduleRow());
    $('recordSchedRows').addEventListener('click', event => {
      const btn = event.target.closest('.sched-remove');
      if (!btn) return;
      const row = btn.closest('.sched-row');
      if (row) row.remove();
      syncSchedEmptyNote();
    });

    $('btnAuditQuery').addEventListener('click', () => {
      state.audit.pageSize = Number($('auditPageSize').value) || 50;
      loadAudit(1);
    });
    $('btnAuditReset').addEventListener('click', () => {
      resetAuditFilters();
      loadAudit(1);
    });
    $('btnAuditRefresh').addEventListener('click', () => {
      loadAudit(state.audit.loaded ? state.audit.page : 1);
    });
    $('btnAuditPrev').addEventListener('click', () => {
      if (state.audit.page > 1) loadAudit(state.audit.page - 1);
    });
    $('btnAuditNext').addEventListener('click', () => {
      const totalPages = Math.max(1, Math.ceil(state.audit.totalCount / Math.max(1, state.audit.pageSize)));
      if (state.audit.page < totalPages) loadAudit(state.audit.page + 1);
    });

    document.addEventListener('visibilitychange', () => {
      if (document.hidden) stopTimers();
      else if (state.token) {
        refreshAll();
        startTimers();
      }
    });

    $('fPollingEnabled').addEventListener('change', () => {
      $('fPollingInterval').disabled = !$('fPollingEnabled').checked;
      $('fPollingStale').disabled = !$('fPollingEnabled').checked;
    });
    $('fWebhookEnabled').addEventListener('change', () => {
      $('fWebhookUrl').disabled = !$('fWebhookEnabled').checked;
      $('fWebhookSecret').disabled = !$('fWebhookEnabled').checked;
    });
  }

  initEventTypeOptions();
  initRecordControls();
  bind();
  setView('ops');
  renderAudit();
  $('fPollingInterval').disabled = true;
  $('fPollingStale').disabled = true;
  $('fWebhookUrl').disabled = true;
  $('fWebhookSecret').disabled = true;
  $('loginOverlay').classList.remove('hidden');
  loadCaptcha();
})();
