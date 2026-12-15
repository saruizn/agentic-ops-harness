(() => {
  let snapshot = null;
  let activeView = 'overview';
  let selectedRepo = 'ALL';
  let incidentFilter = 'ALL';
  let selectedIncidentId = null;

  const VIEW_META = {
    overview: {
      title: 'Operations overview',
      subtitle: 'Review open incidents, approve fixes, and track how your projects behave.',
    },
    incidents: {
      title: 'Incidents',
      subtitle: 'Issues detected from production telemetry, CI checks, and simulated usage tests.',
    },
    runs: {
      title: 'Automated fixes',
      subtitle: 'History of branches and Pull Requests opened after your approval.',
    },
    evals: {
      title: 'Usage tests',
      subtitle: 'Scenario results from simulated users interacting with your MCP servers.',
    },
    policy: {
      title: 'Guardrails & limits',
      subtitle: 'Daily caps, allowed projects, and files protected against automated edits.',
    },
  };

  function esc(value) {
    return String(value ?? '').replace(/[&<>"']/g, ch => ({
      '&': '&amp;',
      '<': '&lt;',
      '>': '&gt;',
      '"': '&quot;',
      "'": '&#39;',
    }[ch]));
  }

  function shortRepo(full) {
    if (!full) return '—';
    const parts = full.split('/');
    return parts.length === 2 ? parts[1] : full;
  }

  function friendlySource(source) {
    switch (source) {
      case 'Otlp': return 'Production (OTLP)';
      case 'McpSimulator': return 'Usage test';
      case 'GitHubCi': return 'CI pipeline';
      default: return source || 'System';
    }
  }

  function friendlyIncidentStatus(status) {
    switch (status) {
      case 'Resolved': return { label: 'Resolved', cls: 'ok' };
      case 'IssueCreated': return { label: 'Needs review', cls: 'pending' };
      default: return { label: 'Open', cls: 'pending' };
    }
  }

  function friendlyRunStatus(status) {
    switch (status) {
      case 'Merged': return { label: 'Merged', cls: 'ok' };
      case 'WaitingHumanReview': return { label: 'Ready for review', cls: 'pending' };
      case 'Dispatched': return { label: 'In progress', cls: 'neutral' };
      case 'Running': return { label: 'Working', cls: 'neutral' };
      case 'BlockedByPolicy': return { label: 'Blocked by rules', cls: 'danger' };
      case 'NeedsHuman': return { label: 'Needs manual review', cls: 'danger' };
      default: return { label: status || 'Queued', cls: 'neutral' };
    }
  }

  function friendlyMode(mode) {
    return mode === 'BugTdd' ? 'Bug fix (with test)' : 'Feature';
  }

  function friendlyIncidentHeadline(inc) {
    if (inc.source === 'McpSimulator') {
      return `Friction in scenario "${inc.requestName}"`;
    }
    if (inc.source === 'GitHubCi') {
      return `CI failure in "${inc.requestName}"`;
    }
    return `Error in ${inc.requestName} (${inc.serviceName})`;
  }

  function showToast(message) {
    const el = document.getElementById('toast');
    el.textContent = message;
    el.classList.add('show');
    window.clearTimeout(showToast._timer);
    showToast._timer = window.setTimeout(() => el.classList.remove('show'), 3000);
  }

  function initTheme() {
    const saved = localStorage.getItem('aoh-theme') || 'dark';
    applyTheme(saved);
  }

  function applyTheme(theme) {
    document.documentElement.setAttribute('data-theme', theme);
    localStorage.setItem('aoh-theme', theme);
    const btn = document.getElementById('themeToggleBtn');
    if (btn) {
      btn.textContent = theme === 'light' ? 'Switch to dark mode' : 'Switch to light mode';
    }
  }

  function toggleTheme() {
    const current = document.documentElement.getAttribute('data-theme') || 'dark';
    applyTheme(current === 'light' ? 'dark' : 'light');
  }

  function populateProjects() {
    if (!snapshot) return;
    const repos = new Set(snapshot.policy?.allowedRepositories || []);
    snapshot.incidents.forEach(i => repos.add(i.repository));
    snapshot.runs.forEach(r => repos.add(r.repository));
    snapshot.evalReports.forEach(e => repos.add(e.repository));

    const select = document.getElementById('repoSelect');
    const prev = selectedRepo;
    const sorted = Array.from(repos).filter(Boolean).sort();
    select.innerHTML = '<option value="ALL">All projects</option>' +
      sorted.map(r => `<option value="${esc(r)}">${esc(shortRepo(r))} (${esc(r)})</option>`).join('');

    select.value = Array.from(select.options).some(o => o.value === prev) ? prev : 'ALL';
    selectedRepo = select.value;
  }

  function matchesSearch(haystack) {
    const q = (document.getElementById('searchInput').value || '').trim().toLowerCase();
    return !q || String(haystack || '').toLowerCase().includes(q);
  }

  function switchView(view) {
    activeView = view;
    document.querySelectorAll('.nav-btn').forEach(btn => {
      btn.classList.toggle('active', btn.dataset.view === view);
    });

    const meta = VIEW_META[view] || VIEW_META.overview;
    document.getElementById('pageTitle').textContent = meta.title;
    document.getElementById('pageSubtitle').textContent = meta.subtitle;

    document.getElementById('summarySection').classList.toggle('hidden', view === 'policy');
    document.getElementById('incidentsWorkspace').classList.toggle('hidden', !(view === 'overview' || view === 'incidents'));
    document.getElementById('usabilitySection').classList.toggle('hidden', view !== 'overview');
    document.getElementById('runsSection').classList.toggle('hidden', !(view === 'overview' || view === 'runs'));
    document.getElementById('evalsSection').classList.toggle('hidden', view !== 'evals');
    document.getElementById('policySection').classList.toggle('hidden', view !== 'policy');

    render();
  }

  function render() {
    if (!snapshot) return;

    const inScope = item => selectedRepo === 'ALL' || item.repository === selectedRepo;
    const allIncidents = snapshot.incidents.filter(inScope);
    const openIncidents = allIncidents.filter(i => i.status !== 'Resolved');
    const runs = snapshot.runs
      .filter(inScope)
      .filter(r => matchesSearch(`${r.repository} #${r.issueNumber} ${r.mode} ${r.status} ${r.modelUsed} ${r.triggeredBy}`));
    const evals = snapshot.evalReports.filter(inScope);

    // Pause / Kill switch state
    const paused = snapshot.state.killSwitchEnabled;
    document.getElementById('pauseCard').classList.toggle('paused', paused);
    document.getElementById('pauseToggle').classList.toggle('on', paused);
    document.getElementById('pauseDesc').textContent = paused
      ? 'Paused manually'
      : 'Running normally';
    document.getElementById('pauseBanner').classList.toggle('hidden', !paused);

    // Sidebar badges
    const incBadge = document.getElementById('navIncidentsCount');
    incBadge.textContent = String(openIncidents.length);
    incBadge.classList.toggle('attention', openIncidents.length > 0);
    document.getElementById('navRunsCount').textContent = String(runs.length);
    document.getElementById('navEvalsCount').textContent = String(evals.length);

    // 3 calm summary cards
    document.getElementById('sumPending').textContent = String(openIncidents.length);
    document.getElementById('sumPendingNote').textContent = openIncidents.length === 0
      ? 'All clear, nothing waiting on you'
      : openIncidents.length === 1
        ? '1 incident waiting for your decision'
        : `${openIncidents.length} incidents waiting for your decision`;

    const limit = snapshot.dailyRunLimit || 10;
    const pct = Math.min(100, Math.round((snapshot.runsToday / limit) * 100));
    document.getElementById('sumRuns').innerHTML = `${snapshot.runsToday} <span class="of">of ${limit}</span>`;
    document.getElementById('sumRunsNote').textContent = `${pct}% of daily limit used`;
    document.getElementById('sumRunsBar').style.width = `${pct}%`;

    const latestEval = evals[0];
    if (latestEval) {
      const score = Math.round(latestEval.taskCompletionRate * 100);
      document.getElementById('sumEval').textContent = `${score}%`;
      document.getElementById('sumEvalNote').textContent =
        `${latestEval.passedScenarios} of ${latestEval.totalScenarios} scenarios passed (${shortRepo(latestEval.repository)})`;
    } else {
      document.getElementById('sumEval').textContent = 'No data';
      document.getElementById('sumEvalNote').textContent = 'No simulated runs recorded yet';
    }

    // Filtered inbox
    const visibleIncidents = allIncidents.filter(i => {
      if (incidentFilter === 'OPEN' && i.status === 'Resolved') return false;
      if (incidentFilter === 'RESOLVED' && i.status !== 'Resolved') return false;
      return matchesSearch(`${i.repository} ${i.serviceName} ${i.requestName} ${i.exceptionType} ${i.title} ${i.summary} ${i.sampleTraceId}`);
    });

    if (!selectedIncidentId || !visibleIncidents.some(i => i.id === selectedIncidentId)) {
      selectedIncidentId = visibleIncidents[0]?.id ?? null;
    }

    const listEl = document.getElementById('incidentList');
    listEl.innerHTML = visibleIncidents.length
      ? visibleIncidents.map(inc => {
          const st = friendlyIncidentStatus(inc.status);
          const dotCls = inc.status === 'Resolved' ? 'done' : (inc.source === 'Otlp' ? 'urgent' : 'pending');
          return `
            <div class="inbox-item ${inc.id === selectedIncidentId ? 'selected' : ''}" data-incident-id="${esc(inc.id)}">
              <div class="inbox-row-top">
                <div class="inbox-title-wrap">
                  <span class="dot ${dotCls}"></span>
                  <span class="inbox-title">${esc(friendlyIncidentHeadline(inc))}</span>
                </div>
                <span class="status-tag ${st.cls}">${esc(st.label)}</span>
              </div>
              <div class="inbox-sub">
                <span>${esc(shortRepo(inc.repository))}</span>
                <span>·</span>
                <span>${esc(friendlySource(inc.source))}</span>
                ${inc.gitHubIssueNumber ? `<span>· Issue #${inc.gitHubIssueNumber}</span>` : ''}
                ${inc.occurrenceCount > 1 ? `<span>· ${inc.occurrenceCount} times</span>` : ''}
              </div>
            </div>`;
        }).join('')
      : '<div class="empty-state">No incidents match the current filter.</div>';

    // Detail / Decision pane
    const selected = visibleIncidents.find(i => i.id === selectedIncidentId);
    const detailEl = document.getElementById('incidentDetail');
    if (selected) {
      const st = friendlyIncidentStatus(selected.status);
      const canApprove = selected.status !== 'Resolved' && Boolean(selected.gitHubIssueNumber) && !paused;
      const helperText = paused
        ? 'Automations are currently paused. Resume them to approve a fix.'
        : selected.status === 'Resolved'
          ? 'This incident is already marked as resolved.'
          : 'Opens a Pull Request with a regression test for your review before merging.';

      detailEl.innerHTML = `
        <div>
          <div style="display:flex; align-items:center; justify-content:space-between; gap:10px; margin-bottom:6px;">
            <span class="status-tag ${st.cls}">${esc(st.label)}</span>
            ${selected.gitHubIssueNumber ? `<span class="mono">Issue #${selected.gitHubIssueNumber}</span>` : ''}
          </div>
          <h3 class="detail-header-title">${esc(friendlyIncidentHeadline(selected))}</h3>
          <div class="detail-meta">
            ${esc(selected.repository)} · ${esc(friendlySource(selected.source))} · ${selected.occurrenceCount} occurrence(s)
          </div>
        </div>

        <div>
          <div class="diagnosis-heading">What happened</div>
          <div class="diagnosis-block">${esc(selected.summary || selected.title)}</div>
        </div>

        <details class="tech-drawer">
          <summary>Show technical details &amp; safeguards</summary>
          <div class="tech-grid">
            <div><div class="field-label">Service</div><div class="mono">${esc(selected.serviceName)}</div></div>
            <div><div class="field-label">Operation</div><div class="mono">${esc(selected.requestName)}</div></div>
            <div><div class="field-label">Error type</div><div class="mono">${esc(selected.exceptionType)}</div></div>
            <div><div class="field-label">Trace ID</div><div class="mono">${esc(selected.sampleTraceId || 'Not available')}</div></div>
            <div><div class="field-label">Protected paths</div><div>${(snapshot.policy?.protectedPathPrefixes || []).length} active rules</div></div>
            <div><div class="field-label">Fix strategy</div><div>Regression test required (TDD)</div></div>
          </div>
        </details>

        <div class="decision-box">
          <div class="decision-row">
            <button id="approveFixBtn" class="btn primary" ${canApprove ? '' : 'disabled'} data-approve-id="${esc(selected.id)}">
              Approve automated fix
            </button>
          </div>
          <div class="decision-helper">${esc(helperText)}</div>
        </div>`;
    } else {
      detailEl.innerHTML = '<div class="empty-state">Select an incident on the left to review what happened and decide whether to launch a fix.</div>';
    }

    // Usability Health (Overview)
    const healthEl = document.getElementById('usabilityBody');
    const healthMeta = document.getElementById('usabilityMeta');
    if (latestEval) {
      healthMeta.textContent = `Latest run · ${shortRepo(latestEval.repository)} · ${latestEval.modelName}`;
      const metrics = [
        {
          name: 'Tasks completed',
          val: `${Math.round(latestEval.taskCompletionRate * 100)}%`,
          pct: Math.round(latestEval.taskCompletionRate * 100),
          caption: `${latestEval.passedScenarios} of ${latestEval.totalScenarios} scenarios passed`,
          color: latestEval.taskCompletionRate >= (snapshot.policy?.minEvalCompletionRate ?? 0.85) ? 'var(--ok)' : 'var(--warn)',
        },
        {
          name: 'Context checked first',
          val: `${Math.round(latestEval.resourceFirstRate * 100)}%`,
          pct: Math.round(latestEval.resourceFirstRate * 100),
          caption: 'Read live state before modifying data',
          color: latestEval.resourceFirstRate >= 0.95 ? 'var(--ok)' : 'var(--warn)',
        },
        {
          name: 'Error recovery',
          val: `${Math.round(latestEval.selfCorrectionRate * 100)}%`,
          pct: Math.round(latestEval.selfCorrectionRate * 100),
          caption: 'Self-corrected on the next step after an error',
          color: latestEval.selfCorrectionRate >= 0.8 ? 'var(--ok)' : 'var(--warn)',
        },
        {
          name: 'Repeated failed calls',
          val: String(latestEval.confusedToolCalls),
          pct: latestEval.confusedToolCalls === 0 ? 100 : Math.max(15, 100 - latestEval.confusedToolCalls * 25),
          caption: latestEval.confusedToolCalls === 0 ? 'No signs of tool confusion' : 'Worth reviewing tool descriptions',
          color: latestEval.confusedToolCalls === 0 ? 'var(--ok)' : 'var(--danger)',
        },
      ];

      healthEl.innerHTML = metrics.map(m => `
        <div class="health-metric">
          <div class="health-top">
            <span class="health-name">${esc(m.name)}</span>
            <span class="health-val">${esc(m.val)}</span>
          </div>
          <div class="progress-line"><div class="progress-fill" style="width:${m.pct}%; background:${m.color};"></div></div>
          <div class="health-caption">${esc(m.caption)}</div>
        </div>`).join('');
    } else {
      healthMeta.textContent = 'No test runs yet';
      healthEl.innerHTML = '<div class="empty-state" style="grid-column: 1 / -1;">Run a usage simulation against your server to measure tool clarity and error recovery.</div>';
    }

    // Runs table
    document.getElementById('runsMeta').textContent = runs.length === 1 ? '1 run' : `${runs.length} runs`;
    document.getElementById('runsBody').innerHTML = runs.length
      ? runs.map(r => {
          const st = friendlyRunStatus(r.status);
          return `
            <tr>
              <td><strong>${esc(shortRepo(r.repository))}</strong> <span class="mono">#${r.issueNumber}</span></td>
              <td>${esc(friendlyMode(r.mode))}</td>
              <td><span class="status-tag ${st.cls}">${esc(st.label)}</span></td>
              <td>${esc(r.triggeredBy)}</td>
              <td class="mono">${esc(r.modelUsed)}</td>
              <td>${r.pullRequestNumber ? `<span class="mono">PR #${r.pullRequestNumber}</span>` : '—'}</td>
              <td class="mono">${r.promptTokens + r.completionTokens}</td>
            </tr>`;
        }).join('')
      : '<tr><td colspan="7" class="empty-state">No automated fixes have been started yet.</td></tr>';

    // Evals matrix
    document.getElementById('evalsMeta').textContent = evals.length === 1 ? '1 report' : `${evals.length} reports`;
    const scenarioRows = evals.flatMap(e => (e.scenarios || []).map(s => ({ e, s })));
    document.getElementById('evalsBody').innerHTML = scenarioRows.length
      ? scenarioRows.map(({ e, s }) => `
          <tr>
            <td><strong>${esc(shortRepo(e.repository))}</strong></td>
            <td>${esc(s.scenarioName)}</td>
            <td><span class="status-tag ${s.passed ? 'ok' : 'danger'}">${s.passed ? 'Passed' : 'Failed'}</span></td>
            <td>${s.readResourceBeforeWrite ? 'Yes' : 'No'}</td>
            <td class="mono">${s.toolCalls}</td>
            <td class="mono">${s.errorResponsesReceived} / ${s.recoveredInOneTurn}</td>
            <td class="mono">${s.confusedCalls}</td>
          </tr>`).join('')
      : '<tr><td colspan="7" class="empty-state">No scenarios recorded yet.</td></tr>';

    // Guardrails view
    const pol = snapshot.policy;
    document.getElementById('policyBody').innerHTML = pol ? `
      <div class="rule-card">
        <h3>Allowed projects</h3>
        <div class="tag-list">
          ${pol.allowedRepositories.length
            ? pol.allowedRepositories.map(r => `<span class="simple-tag">${esc(r)}</span>`).join('')
            : '<span class="field-label">No repository allow-list configured</span>'}
        </div>
      </div>
      <div class="rule-card">
        <h3>Files blocked from automated edits</h3>
        <div class="tag-list">
          ${pol.protectedPathPrefixes.map(p => `<span class="simple-tag">${esc(p)}</span>`).join('')}
        </div>
      </div>
      <div class="rule-card">
        <h3>Safety limits</h3>
        <div class="rule-row"><span>Daily run cap</span><strong>${pol.dailyRunLimit}</strong></div>
        <div class="rule-row"><span>Token budget per run</span><strong>${(pol.defaultTokenBudget / 1000).toFixed(0)}k tokens</strong></div>
        <div class="rule-row"><span>Max iterations per task</span><strong>${pol.defaultMaxIterations}</strong></div>
        <div class="rule-row"><span>Minimum usage test score</span><strong>${Math.round(pol.minEvalCompletionRate * 100)}%</strong></div>
      </div>` : '';
  }

  function getAdminHeaders() {
    const headers = { 'Content-Type': 'application/json' };
    const token = sessionStorage.getItem('harness_admin_token');
    if (token) headers['Authorization'] = `Bearer ${token}`;
    return headers;
  }

  async function postAdminAction(url, body) {
    let res = await fetch(url, {
      method: 'POST',
      headers: getAdminHeaders(),
      body: JSON.stringify(body),
    });
    if (res.status === 401) {
      const entered = window.prompt('Admin token required for this action:');
      if (!entered) return res;
      sessionStorage.setItem('harness_admin_token', entered.trim());
      res = await fetch(url, {
        method: 'POST',
        headers: getAdminHeaders(),
        body: JSON.stringify(body),
      });
      if (res.status === 401) {
        sessionStorage.removeItem('harness_admin_token');
      }
    }
    return res;
  }

  async function refreshDashboard() {
    let res = await fetch('/api/dashboard', { headers: getAdminHeaders() });
    if (res.status === 401) {
      const entered = window.prompt('Admin token required to view dashboard:');
      if (!entered) {
        showToast('Unauthorized — valid admin token required.');
        return;
      }
      sessionStorage.setItem('harness_admin_token', entered.trim());
      res = await fetch('/api/dashboard', { headers: getAdminHeaders() });
      if (res.status === 401) {
        sessionStorage.removeItem('harness_admin_token');
        showToast('Unauthorized — valid admin token required.');
        return;
      }
    }
    if (!res.ok) {
      showToast('Failed to load dashboard data.');
      return;
    }
    snapshot = await res.json();
    populateProjects();
    render();
  }

  async function togglePause() {
    if (!snapshot) return;
    const next = !snapshot.state.killSwitchEnabled;
    const res = await postAdminAction('/api/control/kill-switch', {
      enabled: next,
      reason: next ? 'Paused manually from control center' : null,
      updatedBy: 'human-dashboard',
    });
    if (!res.ok) {
      showToast('Unauthorized — valid admin token required.');
      return;
    }
    showToast(next ? 'Automations paused' : 'Automations resumed');
    await refreshDashboard();
  }

  async function approveFix(incidentId) {
    const res = await postAdminAction(`/api/incidents/${incidentId}/approve-fix`, {});
    if (res.status === 401) {
      showToast('Unauthorized — valid admin token required.');
      return;
    }
    if (!res.ok) {
      showToast('Could not start automated fix.');
      return;
    }
    const outcome = await res.json().catch(() => null);
    if (outcome?.decision && outcome.decision.isAllowed === false) {
      showToast(`Fix blocked: ${outcome.decision.reason || outcome.decision.code || 'policy denied'}`);
      await refreshDashboard();
      return;
    }
    showToast('Fix started — a Pull Request will be opened for your review');
    await refreshDashboard();
  }

  // Event wiring
  document.getElementById('repoSelect').addEventListener('change', e => {
    selectedRepo = e.target.value;
    render();
  });

  document.getElementById('searchInput').addEventListener('input', () => render());
  document.getElementById('refreshBtn').addEventListener('click', () => refreshDashboard());
  document.getElementById('pauseToggle').addEventListener('click', () => togglePause());
  document.getElementById('resumeBannerBtn').addEventListener('click', () => togglePause());
  document.getElementById('themeToggleBtn').addEventListener('click', () => toggleTheme());

  document.querySelectorAll('.nav-btn').forEach(btn => {
    btn.addEventListener('click', () => switchView(btn.dataset.view));
  });

  document.querySelectorAll('.seg-btn').forEach(btn => {
    btn.addEventListener('click', () => {
      incidentFilter = btn.dataset.incFilter;
      document.querySelectorAll('.seg-btn').forEach(b => b.classList.toggle('active', b === btn));
      render();
    });
  });

  document.getElementById('incidentList').addEventListener('click', e => {
    const item = e.target.closest('[data-incident-id]');
    if (item) {
      selectedIncidentId = item.dataset.incidentId;
      render();
    }
  });

  document.getElementById('incidentDetail').addEventListener('click', e => {
    const btn = e.target.closest('[data-approve-id]');
    if (btn && !btn.disabled) {
      approveFix(btn.dataset.approveId);
    }
  });

  initTheme();
  refreshDashboard();
})();
