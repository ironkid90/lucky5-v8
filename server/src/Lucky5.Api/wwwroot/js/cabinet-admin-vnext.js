/**
 * cabinet-admin-vnext.js — Milestone 6 Admin Console & Agent Administration UI.
 *
 * Adds role-aware read-only defaults (admin / auditor / tester), machine health
 * overview with liabilities & deployed SHA, round inspector with recorded-fact
 * replay, safe QA actions with confirmation + audit reason, redacted audit
 * export download, and agent orchestration registry controls.
 */
/* global GAME_CONFIG, apiCall, currentRole, customAlert, customConfirm, customPrompt, escapeHtml, formatNum, formatTransactionDate, loadAdminMachines, showMessage, updateLobbyUsername */
(function attachCabinetAdminVNext(global) {
    'use strict';

    const READ_ROLES = ['admin', 'auditor', 'tester'];
    const ALLOWED_TABS_BY_ROLE = {
        admin: ['dashboard', 'players', 'agents', 'machines', 'rounds', 'agent-tools', 'audit'],
        auditor: ['dashboard', 'players', 'agents', 'machines', 'rounds', 'agent-tools', 'audit'],
        tester: ['agents', 'machines', 'rounds', 'agent-tools']
    };
    let roleInfo = { role: 'player', readOnly: true, capabilities: [] };

    const esc = (value) => (typeof escapeHtml === 'function'
        ? escapeHtml(String(value ?? ''))
        : String(value ?? '').replace(/[&<>"']/g, ch => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[ch])));
    const fmt = (value) => (typeof formatNum === 'function' ? formatNum(value) : Number(value || 0).toLocaleString('en-US'));
    const fmtDate = (value) => (typeof formatTransactionDate === 'function' ? formatTransactionDate(value) : String(value || '—'));
    const GUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

    function normalizeRoundGuid(value) {
        const guid = String(value ?? '').trim().toLowerCase();
        return GUID_PATTERN.test(guid) ? guid : '';
    }

    /**
     * Pure presentation policy for the admin observed-RTP card. The raw ratio stays
     * available as a diagnostic, but an undersized sample is never presented as the
     * headline RTP. No confidence interval is inferred from the observed ratio.
     */
    function observedRtpPresentation(summary = {}) {
        const rounds = Math.max(0, Math.trunc(Number(summary.sampleSize ?? summary.rounds ?? 0) || 0));
        const minimum = Math.max(0, Math.trunc(Number(summary.minimumSampleSize ?? summary.minimumRounds ?? 0) || 0));
        const observedRtp = Number(summary.observedRtp ?? 0);
        const ratio = Number.isFinite(observedRtp) ? `${(observedRtp * 100).toFixed(2)}%` : '—';
        const derivedStatus = rounds <= 0
            ? 'no-sample'
            : (minimum > 0 && rounds < minimum ? 'insufficient-sample' : 'minimum-sample-met');
        const status = String(summary.confidenceStatus || derivedStatus);
        const sample = `${rounds.toLocaleString('en-US')} / ${minimum.toLocaleString('en-US')} ROUNDS`;

        if (rounds <= 0 || status === 'no-sample') {
            return {
                value: 'NO SAMPLE',
                headline: ratio,
                detail: `SAMPLE ${sample} • CONFIDENCE: NO SAMPLE • OBSERVED RATIO ${ratio}`,
                confidence: 'NO SAMPLE',
                tone: 'muted',
                sufficient: false
            };
        }
        if (status === 'insufficient-sample' || (minimum > 0 && rounds < minimum)) {
            return {
                value: 'INSUFFICIENT SAMPLE',
                headline: ratio,
                detail: `SAMPLE ${sample} • CONFIDENCE: NOT ESTABLISHED • OBSERVED RATIO ${ratio} — NOT AN RTP ESTIMATE`,
                confidence: 'NOT ESTABLISHED',
                tone: 'warn',
                sufficient: false
            };
        }
        return {
            value: ratio,
            headline: ratio,
            detail: `SAMPLE ${sample} • CONFIDENCE: DESCRIPTIVE ONLY — NO INTERVAL`,
            confidence: 'DESCRIPTIVE ONLY',
            tone: 'good',
            sufficient: true
        };
    }

    function normalizeRole(role) {
        return String(role || 'player').trim().toLowerCase();
    }

    function currentRoleName() {
        return normalizeRole(typeof currentRole !== 'undefined' ? currentRole : 'player');
    }

    function hasAdminConsoleAccess() {
        return READ_ROLES.includes(currentRoleName());
    }

    function isAdminWriter() {
        return currentRoleName() === 'admin';
    }

    function isTabAllowed(tabName) {
        const allowed = ALLOWED_TABS_BY_ROLE[currentRoleName()] || [];
        return allowed.includes(String(tabName || '').toLowerCase());
    }

    function shortId(value) {
        return String(value || '').replace(/-/g, '').slice(0, 10).toUpperCase() || '—';
    }

    function applyRoleUi() {
        const role = normalizeRole(roleInfo.role || currentRoleName());
        const readOnly = role !== 'admin' || Boolean(roleInfo.readOnly);
        const banner = document.getElementById('admin-role-banner');
        if (banner) {
            const caps = Array.isArray(roleInfo.capabilities) ? roleInfo.capabilities.join(', ') : '';
            banner.textContent = `ROLE: ${role.toUpperCase()} — ${readOnly ? 'READ-ONLY (DEFAULT)' : 'ADMIN FULL CONTROL'}${caps ? ` • CAPABILITIES: ${caps}` : ''}`;
            banner.dataset.role = role;
            banner.dataset.readOnly = String(readOnly);
        }
        document.getElementById('admin-screen')?.classList.toggle('admin-readonly', readOnly);

        document.querySelectorAll('[data-admin-write]').forEach(el => {
            el.hidden = readOnly;
            if (el instanceof HTMLButtonElement) el.disabled = readOnly;
        });

        const allowed = ALLOWED_TABS_BY_ROLE[role] || [];
        document.querySelectorAll('.admin-tab-btn').forEach(btn => {
            const tab = btn.dataset.tab;
            const allowedTab = allowed.includes(tab);
            btn.hidden = !allowedTab;
            btn.disabled = !allowedTab;
        });

        const activeBtn = document.querySelector('.admin-tab-btn.is-active');
        if (!activeBtn || !allowed.includes(activeBtn.dataset.tab)) {
            const fallbackTab = role === 'tester' ? 'machines' : 'dashboard';
            document.querySelector(`.admin-tab-btn[data-tab="${fallbackTab}"]`)?.click();
        }
    }

    async function refreshRoleAndUi() {
        try {
            const info = await apiCall('GET', GAME_CONFIG.api.adminRoleMe);
            roleInfo = {
                role: normalizeRole(info.role),
                readOnly: Boolean(info.readOnly),
                capabilities: Array.isArray(info.capabilities) ? info.capabilities : []
            };
            if (typeof currentRole !== 'undefined') currentRole = roleInfo.role;
            sessionStorage.setItem('lucky5_role', roleInfo.role);
            if (typeof updateLobbyUsername === 'function') updateLobbyUsername();
        } catch {
            roleInfo = {
                role: currentRoleName(),
                readOnly: currentRoleName() !== 'admin',
                capabilities: []
            };
        }
        applyRoleUi();
        return roleInfo;
    }

    async function loadAdminMachineOverview() {
        const wrap = document.getElementById('admin-machine-overview-list');
        if (!wrap || !hasAdminConsoleAccess()) return;
        wrap.innerHTML = '<div class="wallet-history-empty">LOADING MACHINE OVERVIEW...</div>';
        try {
            const rows = await apiCall('GET', GAME_CONFIG.api.adminMachineOverview);
            if (!rows || !rows.length) {
                wrap.innerHTML = '<div class="wallet-history-empty">NO MACHINE OVERVIEW DATA</div>';
                return;
            }
            wrap.innerHTML = '';
            rows.forEach(row => {
                const div = document.createElement('div');
                div.className = 'wallet-history-row admin-data-row';
                div.innerHTML = `
                    <div class="wallet-history-info">
                        <div class="wallet-history-type">#${esc(row.machineId)} ${esc(String(row.name || 'MACHINE').toUpperCase())} <span class="admin-badge ${row.isOpen ? 'is-good' : 'is-warn'}">${row.isOpen ? 'OPEN' : 'DISABLED'}</span></div>
                        <div class="wallet-history-date">CONFIG ${esc(row.configVersion || '—')} • SHA ${esc(shortId(row.configSha256 || ''))} • DEPLOYED ${esc(row.deployedSha || 'unknown')}</div>
                        <div class="wallet-history-date">ROUND ${esc(row.currentRoundId ? shortId(row.currentRoundId) : '—')} (${esc(row.currentRoundState || 'idle')}) • CONNECTIONS ${Number(row.activeConnections || 0)} • ACTIVE ROUNDS ${Number(row.activeRounds || 0)}</div>
                        <div class="wallet-history-date">PENDING LIABILITIES ${fmt(row.pendingLiabilities || 0)} • ROUNDS ${Number(row.roundCount || 0)} • DOOR ${esc(row.doorState || '—')} • LAST ${esc(row.lastRoundUtc ? fmtDate(row.lastRoundUtc) : '—')}</div>
                    </div>
                `;
                wrap.appendChild(div);
            });
        } catch (error) {
            wrap.innerHTML = `<div class="wallet-history-empty">${esc(error.message)}</div>`;
        }
    }

    async function runAdminQaAction(action) {
        if (!isAdminWriter()) {
            if (typeof customAlert === 'function') await customAlert('READ-ONLY ROLE', 'Only an Admin can run QA actions.');
            return;
        }
        const machineIdRaw = document.getElementById('qa-machine-id')?.value?.trim() || '';
        const targetUser = document.getElementById('qa-target-user')?.value?.trim() || '';
        const amountRaw = document.getElementById('qa-amount')?.value?.trim() || '';
        const reason = document.getElementById('qa-reason')?.value?.trim() || '';
        if (!reason) {
            await customAlert('AUDIT REASON REQUIRED', 'Enter a non-empty audit reason before running a QA action.');
            return;
        }
        const machineId = machineIdRaw ? Number(machineIdRaw) : null;
        if ((action !== 'simulated_credit_seed' || machineId) && (!Number.isInteger(machineId) || machineId <= 0)) {
            await customAlert('MACHINE ID REQUIRED', 'Enter a valid positive machine ID.');
            return;
        }
        let amount = null;
        if (action === 'simulated_credit_seed') {
            if (!/^[0-9a-fA-F-]{36}$/.test(targetUser)) {
                await customAlert('TARGET USER REQUIRED', 'Enter a valid target user GUID to seed simulated credits.');
                return;
            }
            amount = Number(amountRaw);
            if (!Number.isInteger(amount) || amount <= 0 || amount > 1000000) {
                await customAlert('INVALID AMOUNT', 'Seed amount must be a whole number between 1 and 1,000,000.');
                return;
            }
        }
        const yes = await customConfirm('CONFIRM QA ACTION', `${action.replace(/_/g, ' ').toUpperCase()}? Reason: ${reason}`);
        if (!yes) return;
        try {
            const result = await apiCall('POST', GAME_CONFIG.api.adminQaActions, {
                action,
                machineId,
                targetUserId: action === 'simulated_credit_seed' ? targetUser : null,
                amount,
                reason,
                confirmed: true
            });
            const reasonEl = document.getElementById('qa-reason');
            if (reasonEl) reasonEl.value = '';
            if (typeof showMessage === 'function') showMessage(result?.message || 'QA ACTION COMPLETE', 'win');
            await loadAdminMachineOverview();
            if (typeof loadAdminMachines === 'function') await loadAdminMachines();
        } catch (error) {
            await customAlert('QA ACTION FAILED', error.message);
        }
    }

    async function loadAdminRounds() {
        const wrap = document.getElementById('admin-rounds-list');
        if (!wrap || !hasAdminConsoleAccess()) return;
        wrap.innerHTML = '<div class="wallet-history-empty">LOADING RECENT ROUNDS...</div>';
        try {
            const rounds = await apiCall('GET', `${GAME_CONFIG.api.adminRounds}?take=30`);
            if (!rounds || !rounds.length) {
                wrap.innerHTML = '<div class="wallet-history-empty">NO RECORDED ROUNDS YET</div>';
                return;
            }
            wrap.innerHTML = '';
            rounds.forEach(round => {
                const row = document.createElement('div');
                row.className = 'wallet-history-row admin-data-row';
                row.dataset.roundGuid = round.roundId;
                row.innerHTML = `
                    <div class="wallet-history-info">
                        <div class="wallet-history-type">ROUND ${esc(shortId(round.roundId))} <span class="admin-badge ${round.isCompleted ? (round.outstandingAward > 0 ? 'is-warn' : 'is-good') : 'is-muted'}">${round.isCompleted ? (round.outstandingAward > 0 ? 'SETTLEMENT PENDING' : 'SETTLED') : 'IN PROGRESS'}</span></div>
                        <div class="wallet-history-date">#${esc(round.machineId)} ${esc(round.machineName || '')} • ${esc(String(round.username || '').toUpperCase())} • ${esc(round.handRank || '—')}</div>
                        <div class="wallet-history-date">BET ${fmt(round.betAmount)} • WIN ${fmt(round.winAmount)} • SETTLED ${fmt(round.settledAmount)} • PENDING ${fmt(round.outstandingAward)} • ${esc(fmtDate(round.createdUtc))}</div>
                    </div>
                    <div class="admin-row-actions">
                        <button class="lobby-btn lobby-btn-sm" type="button" data-inspect-round data-round-guid="${esc(round.roundId)}">INSPECT</button>
                    </div>
                `;
                wrap.appendChild(row);
                // Bind the row's authoritative GUID directly to its own button. Never
                // round-trip the identifier through an attribute or dataset lookup.
                const inspectButton = row.querySelector('[data-inspect-round]');
                inspectButton?.addEventListener('click', () => inspectAdminRound(round.roundId));
            });
        } catch (error) {
            wrap.innerHTML = `<div class="wallet-history-empty">${esc(error.message)}</div>`;
        }
    }

    function renderAdminRoundDetail(detail) {
        const el = document.getElementById('admin-round-detail');
        if (!el) return;
        const du = detail.doubleUpChain || {};
        const postings = (detail.postings || []).map(p =>
            `<div class="wallet-history-date">${esc(fmtDate(p.createdUtc))} • ${esc(p.type)} ${fmt(p.amount)} • BAL ${fmt(p.balanceAfter)} • REF ${esc(p.reference)}</div>`
        ).join('') || '<div class="wallet-history-date">NO POSTINGS RECORDED</div>';
        const takeHalfPostings = (du.takeHalfPostings || []).map(p =>
            `<div class="wallet-history-date">TAKE HALF ${fmt(p.amount)} • ${esc(fmtDate(p.createdUtc))} • BAL ${fmt(p.balanceAfter)}</div>`
        ).join('') || '<div class="wallet-history-date">NO TAKE HALF POSTINGS</div>';
        const commands = (detail.commands || []).map((c, i) =>
            `<div class="wallet-history-date">${i + 1}. ${esc(c.commandType)} • STATUS ${esc(c.status)}${c.errorCode ? ` [${esc(c.errorCode)}]` : ''} • VER ${Number(c.expectedStateVersion)}→${Number(c.stateVersion)} • SEQ ${Number(c.sequenceNumber)}${c.isRetry ? ' • RETRY' : ''}${c.accepted ? '' : ' • REJECTED'}</div>`
        ).join('') || '<div class="wallet-history-date">NO COMMAND RECORDS</div>';
        const events = (detail.events || []).map(e =>
            `<div class="wallet-history-date">${esc(e.eventType)} • v${Number(e.stateVersion)} • seq ${Number(e.sequenceNumber)} • ${esc(fmtDate(e.createdUtc))}</div>`
        ).join('') || '<div class="wallet-history-date">NO EVENT RECORDS</div>';
        const replayText = detail.replayMatchesRecordedFacts === true
            ? 'VERIFIED MATCH — replayed deterministically from recorded facts (no new random draw).'
            : detail.replayMatchesRecordedFacts === false
                ? 'MISMATCH — recorded final cards differ from replayed facts.'
                : `NOT REPLAYABLE${detail.replayError ? `: ${detail.replayError}` : ' (round not completed/settled yet)'}`;

        el.style.display = 'block';
        el.innerHTML = `
            <div class="wallet-history-row admin-data-row" style="display:block;">
                <div class="wallet-history-type">ROUND ${esc(shortId(detail.roundId))} <span class="admin-badge">#${esc(detail.machineId)} ${esc(detail.machineName)}</span> <span class="admin-badge">${esc(String(detail.username || '').toUpperCase())}</span></div>
                <div class="wallet-history-date">RULES ${esc(detail.rulesVersion || '—')} • CONFIG ${esc(detail.configVersion || '—')} • DEPLOYED ${esc(detail.deployedSha || 'unknown')}</div>
                <div class="wallet-history-date">BET ${fmt(detail.betAmount)} • WIN ${fmt(detail.winAmount)} • ORIGINAL ${fmt(detail.originalWinAmount)} • JACKPOT ${fmt(detail.jackpotWinAmount)} • SETTLED ${fmt(detail.settledAmount)} • OUTSTANDING ${fmt(detail.outstandingAward)}</div>
                <div class="wallet-history-date">TOTAL DEBITS ${fmt(detail.totalDebits)} • TOTAL AWARDS ${fmt(detail.totalAwards)} • RETRIES ${Number(detail.retryCount || 0)} • RECONNECTS ${Number(detail.reconnectCount || 0)} • TAKE HALF USED ${detail.takeHalfUsed ? 'YES' : 'NO'} (STEP ${detail.lastTakeHalfStep ?? '—'})</div>
                <div class="wallet-history-date">DOUBLE-UP: entered=${detail.enteredDoubleUp ? 'YES' : 'NO'} • step=${Number(du.currentRoundIndex || 0)} • switches=${Number(du.switchCountInRound || 0)} • lucky=${Number(du.luckyHitCount || 0)} • noLose=${du.isNoLoseActive ? 'YES' : 'NO'} • amount=${fmt(du.currentAmount || 0)} • cashout=${fmt(du.cashoutCredits || 0)} • terminal=${du.isTerminal ? 'YES' : 'NO'} ${du.terminalOutcome ? `(${esc(du.terminalOutcome)})` : ''}</div>
                <div class="wallet-history-title" style="margin-top:8px;">POSTINGS</div>
                ${postings}
                <div class="wallet-history-title" style="margin-top:8px;">TAKE HALF POSTINGS (${Number(du.takeHalfCount || 0)})</div>
                ${takeHalfPostings}
                <div class="wallet-history-title" style="margin-top:8px;">COMMAND SEQUENCE (${(detail.commands || []).length})</div>
                ${commands}
                <div class="wallet-history-title" style="margin-top:8px;">EVENTS (${(detail.events || []).length})</div>
                ${events}
                <div class="wallet-history-title" style="margin-top:8px;">RECORDED-FACT REPLAY</div>
                <div id="admin-round-replay-result" class="wallet-history-date">${esc(replayText)}</div>
                <div class="wallet-deposit-withdraw" style="margin-top:6px;">
                    <button class="lobby-btn wallet-action-btn" id="admin-round-replay-btn">REPLAY FROM RECORDED FACTS</button>
                </div>
            </div>
        `;
        document.getElementById('admin-round-replay-btn')?.addEventListener('click', () => replayAdminRound(detail.roundId));
    }

    async function inspectAdminRound(roundId) {
        const normalizedRoundId = normalizeRoundGuid(roundId);
        if (!normalizedRoundId) {
            await customAlert('INVALID ROUND ID', 'Enter a valid round GUID to inspect.');
            return;
        }
        try {
            const detail = await apiCall('GET', GAME_CONFIG.api.adminRoundInspect(normalizedRoundId));
            renderAdminRoundDetail(detail);
        } catch (error) {
            await customAlert('ROUND INSPECT FAILED', error.message);
        }
    }

    async function replayAdminRound(roundId) {
        const el = document.getElementById('admin-round-replay-result');
        try {
            const replay = await apiCall('GET', GAME_CONFIG.api.adminRoundReplay(roundId));
            if (el) el.textContent = `REPLAY ${replay.matches ? 'MATCH' : 'MISMATCH'} — recorded-fact replay only (${replay.replayNote || 'no new random draw'})`;
            if (typeof showMessage === 'function') showMessage(replay.matches ? 'REPLAY VERIFIED' : 'REPLAY MISMATCH', replay.matches ? 'win' : 'lose');
        } catch (error) {
            if (el) el.textContent = `REPLAY ERROR: ${error.message}`;
        }
    }

    async function loadAdminAgentRegistry() {
        const wrap = document.getElementById('admin-agent-tools-list');
        const auditWrap = document.getElementById('admin-agent-tools-audit');
        if (!wrap || !hasAdminConsoleAccess()) return;
        wrap.innerHTML = '<div class="wallet-history-empty">LOADING AGENT REGISTRY...</div>';
        try {
            const view = await apiCall('GET', GAME_CONFIG.api.adminAgentRegistry);
            const agents = Array.isArray(view?.agents) ? view.agents : [];
            if (!agents.length) {
                wrap.innerHTML = '<div class="wallet-history-empty">NO REGISTERED AGENTS</div>';
            } else {
                wrap.innerHTML = '';
                agents.forEach(agent => {
                    const row = document.createElement('div');
                    row.className = 'wallet-history-row admin-data-row';
                    const dupe = agent.duplicateWorkDetected
                        ? ` <span class="admin-badge is-warn">DUPLICATE WORK: ${esc((agent.duplicateWith || []).join(', '))} (${esc(agent.duplicateReason || '')})</span>`
                        : '';
                    const buttons = [];
                    if (agent.status === 'running' || agent.status === 'lease_expired') buttons.push(`<button class="lobby-btn lobby-btn-sm" data-agent-control="pause" data-agent-id="${esc(agent.agentId)}" data-admin-write>PAUSE</button>`);
                    if (agent.paused) buttons.push(`<button class="lobby-btn lobby-btn-sm" data-agent-control="resume" data-agent-id="${esc(agent.agentId)}" data-admin-write>RESUME</button>`);
                    if (!agent.stopped) buttons.push(`<button class="lobby-btn lobby-btn-sm" data-agent-control="stop" data-agent-id="${esc(agent.agentId)}" data-admin-write>STOP</button>`);
                    row.innerHTML = `
                        <div class="wallet-history-info">
                            <div class="wallet-history-type">${esc(agent.name)} <span class="admin-badge is-muted">${esc(agent.agentId)}</span> <span class="admin-badge ${agent.status === 'running' ? 'is-good' : agent.status === 'paused' ? 'is-warn' : 'is-muted'}">${esc(String(agent.status || '').toUpperCase())}</span>${dupe}</div>
                            <div class="wallet-history-date">OWNER ${esc(agent.owner)} • CAPABILITIES ${esc((agent.capabilities || []).join(', ') || '—')}</div>
                            <div class="wallet-history-date">BRANCH ${esc(agent.branch)} • SHA ${esc(agent.commitSha)} • TASK ${esc(agent.taskId)} — ${esc(agent.taskTitle)}</div>
                            <div class="wallet-history-date">LEASE EXPIRES ${esc(fmtDate(agent.leaseExpiresUtc))} • HEARTBEAT ${esc(fmtDate(agent.heartbeatUtc))} • EVIDENCE ${esc(agent.evidencePath || '—')}</div>
                            <div class="wallet-history-date">BLOCKER ${esc(agent.blockerState || 'NONE')}</div>
                        </div>
                        <div class="admin-row-actions" style="display:flex;flex-direction:column;gap:4px;">${buttons.join('')}</div>
                    `;
                    wrap.appendChild(row);
                });
                wrap.querySelectorAll('[data-agent-control]').forEach(btn => {
                    btn.addEventListener('click', () => controlAdminAgent(btn.dataset.agentId, btn.dataset.agentControl));
                });
            }
            if (auditWrap) {
                const trail = Array.isArray(view?.auditTrail) ? view.auditTrail.slice(0, 100) : [];
                auditWrap.innerHTML = trail.length ? '' : '<div class="wallet-history-empty">NO AGENT AUDIT EVENTS</div>';
                trail.forEach(ev => {
                    const row = document.createElement('div');
                    row.className = 'wallet-history-row admin-data-row';
                    row.innerHTML = `<div class="wallet-history-info"><div class="wallet-history-type">${esc(String(ev.action || '').toUpperCase())} • ${esc(ev.agentId)} <span class="admin-badge">${esc(ev.outcome || '')}</span></div><div class="wallet-history-date">${esc(ev.owner || '')} • ${esc(ev.branch || '')} ${esc(ev.commitSha || '')} • ${esc(ev.reason || '')} • ${esc(fmtDate(ev.atUtc))}</div></div>`;
                    auditWrap.appendChild(row);
                });
            }
            applyRoleUi();
        } catch (error) {
            wrap.innerHTML = `<div class="wallet-history-empty">${esc(error.message)}</div>`;
        }
    }

    async function controlAdminAgent(agentId, action) {
        if (!isAdminWriter()) return;
        const reason = await customPrompt('AGENT CONTROL', `Reason to ${action} agent ${agentId}:`, '', false, v => v.trim() ? null : 'Reason is required');
        if (!reason) return;
        try {
            await apiCall('POST', `${GAME_CONFIG.api.adminAgentRegistry}/${encodeURIComponent(agentId)}/${encodeURIComponent(action)}`, { reason: reason.trim() });
            if (typeof showMessage === 'function') showMessage(`AGENT ${action.toUpperCase()}D`, 'win');
            await loadAdminAgentRegistry();
        } catch (error) {
            await customAlert('AGENT CONTROL FAILED', error.message);
        }
    }

    async function exportRedactedAuditCsv() {
        try {
            const authToken = sessionStorage.getItem('lucky5_token');
            const res = await fetch(GAME_CONFIG.api.adminAuditExportRedacted, {
                headers: authToken ? { Authorization: `Bearer ${authToken}` } : {}
            });
            if (!res.ok) throw new Error(`Export failed (${res.status})`);
            const blob = await res.blob();
            const url = URL.createObjectURL(blob);
            const a = document.createElement('a');
            a.href = url;
            a.download = 'lucky5-audit-redacted.csv';
            document.body.appendChild(a);
            a.click();
            a.remove();
            setTimeout(() => URL.revokeObjectURL(url), 1000);
            if (typeof showMessage === 'function') showMessage('REDACTED AUDIT EXPORTED', 'win');
        } catch (error) {
            await customAlert('EXPORT FAILED', error.message);
        }
    }

    function wireAdminTools() {
        document.getElementById('qa-temp-reset-btn')?.addEventListener('click', () => runAdminQaAction('temporary_reset'));
        document.getElementById('qa-seed-credits-btn')?.addEventListener('click', () => runAdminQaAction('simulated_credit_seed'));
        document.getElementById('qa-cabinet-disable-btn')?.addEventListener('click', () => runAdminQaAction('cabinet_disable'));
        document.getElementById('qa-cabinet-enable-btn')?.addEventListener('click', () => runAdminQaAction('cabinet_enable'));
        document.getElementById('admin-round-refresh-btn')?.addEventListener('click', loadAdminRounds);
        document.getElementById('admin-round-inspect-btn')?.addEventListener('click', () => inspectAdminRound(document.getElementById('admin-round-id')?.value?.trim() || ''));
        document.getElementById('admin-agent-tools-refresh-btn')?.addEventListener('click', loadAdminAgentRegistry);
        document.getElementById('admin-audit-export-redacted-btn')?.addEventListener('click', exportRedactedAuditCsv);
        document.getElementById('admin-machine-refresh-btn')?.addEventListener('click', loadAdminMachineOverview);
    }

    if (typeof document !== 'undefined') {
        if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', wireAdminTools);
        else wireAdminTools();
    }

    global.CabinetAdminVNext = Object.freeze({
        hasAdminConsoleAccess,
        isAdminWriter,
        isTabAllowed,
        refreshRoleAndUi,
        applyRoleUi,
        loadAdminMachineOverview,
        loadAdminRounds,
        inspectAdminRound,
        replayAdminRound,
        runAdminQaAction,
        loadAdminAgentRegistry,
        exportRedactedAuditCsv,
        normalizeRoundGuid,
        observedRtpPresentation
    });
})(typeof window !== 'undefined' ? window : globalThis);
