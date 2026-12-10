// Rhodes Closure B page: B's jobs and goals (status, notes, reports, cancel), which engine he's on, and an editor for the
// character files (closure-b.md, persona.md, code-style.md), which are read fresh on every job and reply.
// Needs rhodes-common.js loaded first (addElement, readErrorText, showDialog, showNotice, formatAge, startModelStatusPolling).
'use strict';

const refreshMilliseconds = 5000;
const statusLabels = { queued: 'WAITING', running: 'WORKING', paused: 'PAUSED', done: 'DONE', failed: 'FAILED', cancelled: 'CANCELLED', stopped: 'STOPPED' };
const activeStatuses = ['queued', 'running', 'paused'];
const characterHelpTexts = {
    b: 'Closure B\'s whole character. An optional first line "name: …" sets the name on his cards. Keep it short: haven reads it at the start of every job. Applies from the next job.',
    a: 'Closure A\'s persona, her system prompt. Applies from her next reply (the first one re-reads her whole prompt once).',
    'code-style': 'Shapto\'s code style, added after both characters.',
};

const jobListElement = document.getElementById('jobList');
const detailPanel = document.getElementById('detailPanel');
let selectedJobId = null;
let selectedJobFinished = false;
let currentCharacter = 'b';
let characterDirty = false;

async function fetchJson(url, options) {
    const response = await fetch(url, options);
    if (!response.ok) throw new Error(await readErrorText(response));
    const responseText = await response.text();
    return responseText ? JSON.parse(responseText) : null;
}

// ---------- jobs ----------

function describeJob(job) {
    const kindText = job.kind === 'goal' || job.kind === 'team' ? job.kind + ' · round ' + job.goalRounds + '/' + job.goalMaximumRounds : 'job';
    const whenText = job.finishedAt ? 'finished ' + formatAge(job.finishedAt) : job.startedAt ? 'started ' + formatAge(job.startedAt) : 'queued ' + formatAge(job.createdAt);
    return kindText + ' · ' + whenText + (job.engine ? ' · on ' + job.engine : '') + ' · ' + job.toolCalls + ' tool calls';
}

function createJobRow(job) {
    const rowElement = document.createElement('article');
    rowElement.className = 'trigger-row-item' + (job.id === selectedJobId ? ' selected' : '');
    rowElement.dataset.status = job.status;
    rowElement.id = 'job-' + job.id;
    rowElement.setAttribute('role', 'listitem');
    const rowButton = addElement(rowElement, 'button', 'job-row-button');
    rowButton.type = 'button';
    rowButton.addEventListener('click', () => openJob(job.id));
    const topLine = addElement(rowButton, 'div', 'memory-top');
    addElement(topLine, 'span', 'trigger-dot', '●');
    addElement(topLine, 'span', 'trigger-name', '#' + job.id + ' ' + job.title);
    addElement(topLine, 'span', 'type-badge trigger-action', statusLabels[job.status] || job.status.toUpperCase());
    addElement(rowButton, 'div', 'mono trigger-meta', describeJob(job));
    if (job.outcome) addElement(rowButton, 'div', 'mono trigger-meta', job.outcome);
    return rowElement;
}

async function loadJobs() {
    let jobs;
    try {
        jobs = await fetchJson('/jobs?limit=40');
    } catch (loadError) {
        jobListElement.replaceChildren();
        addElement(jobListElement, 'span', 'readout-empty', "couldn't load the jobs: " + loadError.message);
        return;
    }

    const listFragment = document.createDocumentFragment();
    for (const job of jobs) listFragment.appendChild(createJobRow(job));
    if (jobs.length === 0) addElement(listFragment, 'span', 'readout-empty', 'no jobs yet · Closure hands them out with dispatch_job, or start_goal after a /goal');
    jobListElement.replaceChildren(listFragment);
    const activeCount = jobs.filter(job => activeStatuses.includes(job.status)).length;
    document.getElementById('jobsNote').textContent = activeCount === 0 ? 'nothing running' : activeCount + ' waiting, running or paused';
}

function addDetailBlock(parentElement, label, text) {
    if (!text) return;
    addElement(parentElement, 'span', 'setting-key mono', label);
    addElement(parentElement, 'pre', 'job-detail-block', text);
}

async function openJob(jobId) {
    selectedJobId = jobId;
    let jobView;
    try {
        jobView = await fetchJson('/jobs/' + jobId);
    } catch (loadError) {
        await showNotice("COULDN'T OPEN THE JOB", loadError.message);
        return;
    }

    const job = jobView.job;
    selectedJobFinished = !activeStatuses.includes(job.status);
    document.getElementById('detailHeading').textContent = '#' + job.id + ' · ' + job.title.toUpperCase();
    document.getElementById('detailNote').textContent = statusLabels[job.status] || job.status;
    const detailElement = document.getElementById('jobDetail');
    detailElement.replaceChildren();
    addElement(detailElement, 'div', 'mono trigger-meta', describeJob(job) + (job.outcome ? ' · ' + job.outcome : ''));
    if (job.kind === 'goal') addDetailBlock(detailElement, 'GOAL', 'workspace/' + job.goalFolder + '\nDone when this exits 0: ' + job.goalCheck + '\nBudget: ' + job.goalMaximumRounds + ' rounds or ' + job.goalMaximumMinutes + ' min');
    if (job.kind === 'team') addDetailBlock(detailElement, 'TEAM', (job.goalFolder ? 'workspace/' + job.goalFolder + ' · branch rhodes-team-' + job.id : 'read-only') + (job.goalCheck ? '\nCheck: ' + job.goalCheck : '') + '\nBudget: ' + job.goalMaximumRounds + ' rounds or ' + job.goalMaximumMinutes + ' min');
    if (job.status === 'running') addDetailBlock(detailElement, 'RIGHT NOW', (jobView.activity || []).length > 0 ? jobView.activity.join('\n') : 'no turn running (between rounds, or waiting for the laptop)');
    if (job.status === 'paused') addDetailBlock(detailElement, 'PAUSED', 'Stopped where it was; notes' + (job.kind === 'goal' ? ' and round count' : '') + ' are kept. RESUME puts it back in the queue. Paused time doesn\'t count against the time budget.');
    addDetailBlock(detailElement, 'BRIEF', job.brief);
    addDetailBlock(detailElement, 'YOUR MESSAGES', jobView.messages);
    addDetailBlock(detailElement, 'LAST CHECK', job.lastCheckOutput);
    addDetailBlock(detailElement, 'NOTES', jobView.notes);
    addDetailBlock(detailElement, 'TEAM CHANNEL', jobView.channel);
    addDetailBlock(detailElement, 'REPORT', job.report);
    document.getElementById('cancelJobButton').hidden = !activeStatuses.includes(job.status);
    document.getElementById('pauseJobButton').hidden = !(job.status === 'queued' || job.status === 'running');
    document.getElementById('resumeJobButton').hidden = job.status !== 'paused';
    document.getElementById('jobMessageArea').hidden = !activeStatuses.includes(job.status);
    detailPanel.hidden = false;
    jobListElement.querySelectorAll('.trigger-row-item').forEach(rowElement => rowElement.classList.toggle('selected', rowElement.id === 'job-' + jobId));
}

document.getElementById('closeDetailButton').addEventListener('click', () => {
    detailPanel.hidden = true;
    selectedJobId = null;
    loadJobs();
});
document.getElementById('cancelJobButton').addEventListener('click', async () => {
    if (selectedJobId === null) return;
    const confirmed = await showDialog({ title: 'CANCEL JOB #' + selectedJobId + '?', message: 'B stops where he is. His notes so far are kept.', confirmText: 'CANCEL JOB', cancelText: 'KEEP IT', danger: true });
    if (!confirmed) return;
    try {
        await fetchJson('/jobs/' + selectedJobId + '/cancel', { method: 'POST' });
    } catch (cancelError) {
        await showNotice("COULDN'T CANCEL", cancelError.message);
    }
    openJob(selectedJobId);
    loadJobs();
});

async function runJobAction(actionName, failureTitle) {
    if (selectedJobId === null) return;
    try {
        await fetchJson('/jobs/' + selectedJobId + '/' + actionName, { method: 'POST' });
    } catch (actionError) {
        await showNotice(failureTitle, actionError.message);
    }
    openJob(selectedJobId);
    loadJobs();
}

document.getElementById('pauseJobButton').addEventListener('click', () => runJobAction('pause', "COULDN'T PAUSE"));
document.getElementById('resumeJobButton').addEventListener('click', () => runJobAction('resume', "COULDN'T RESUME"));

document.getElementById('sendJobMessageButton').addEventListener('click', async () => {
    const messageInput = document.getElementById('jobMessageInput');
    const messageText = messageInput.value.trim();
    if (selectedJobId === null || !messageText) return;
    const sendButton = document.getElementById('sendJobMessageButton');
    sendButton.disabled = true;
    try {
        await fetchJson('/jobs/' + selectedJobId + '/message', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ text: messageText }),
        });
        messageInput.value = '';
    } catch (sendError) {
        await showNotice("COULDN'T SEND", sendError.message);
    } finally {
        sendButton.disabled = false;
    }
    openJob(selectedJobId);
});

// ---------- engine ----------

async function refreshStatus() {
    const statusElement = document.getElementById('engineStatus');
    let status;
    try {
        status = await fetchJson('/jobs/status');
    } catch {
        statusElement.replaceChildren();
        addElement(statusElement, 'dt', null, "can't reach the core");
        return;
    }

    document.getElementById('workerName').textContent = status.name.toUpperCase();
    const havenText = status.haven.state + (status.haven.detail ? ' · ' + status.haven.detail : '');
    const rows = [
        ['haven', havenText, status.haven.state === 'online' ? 'good' : 'muted'],
        ['busy on haven', status.haven.busyWith || 'no', status.haven.busyWith ? 'good' : 'muted'],
        ['busy on laptop', status.laptopBusyWith || 'no', status.laptopBusyWith ? 'warning' : 'muted'],
        ['waiting jobs', status.waitingFor || '—', status.waitingFor ? 'warning' : 'muted'],
    ];
    const statusFragment = document.createDocumentFragment();
    for (const [label, value, tone] of rows) {
        addElement(statusFragment, 'dt', null, label);
        addElement(statusFragment, 'dd', 'engine-' + tone, value);
    }
    statusElement.replaceChildren(statusFragment);
}

// ---------- characters ----------

async function loadCharacter(which) {
    if (characterDirty && !await showDialog({ title: 'DROP YOUR CHANGES?', message: "The file you're editing has unsaved changes.", confirmText: 'DROP THEM', cancelText: 'KEEP EDITING', danger: true })) return;
    currentCharacter = which;
    document.querySelectorAll('.type-tab[data-which]').forEach(tabElement => tabElement.setAttribute('aria-selected', String(tabElement.dataset.which === which)));
    document.getElementById('characterHelp').textContent = characterHelpTexts[which];
    document.getElementById('characterMessage').textContent = '';
    try {
        const response = await fetch('/personas/' + which);
        if (!response.ok) throw new Error(await readErrorText(response));
        document.getElementById('characterText').value = await response.text();
        characterDirty = false;
        document.getElementById('characterNote').textContent = '';
    } catch (loadError) {
        document.getElementById('characterMessage').textContent = "couldn't load: " + loadError.message;
    }
}

document.querySelectorAll('.type-tab[data-which]').forEach(tabElement => tabElement.addEventListener('click', () => loadCharacter(tabElement.dataset.which)));
document.getElementById('characterText').addEventListener('input', () => {
    characterDirty = true;
    document.getElementById('characterNote').textContent = 'unsaved';
});
document.getElementById('characterReloadButton').addEventListener('click', () => loadCharacter(currentCharacter));
document.getElementById('characterSaveButton').addEventListener('click', async () => {
    try {
        await fetchJson('/personas/' + currentCharacter, { method: 'PUT', headers: { 'Content-Type': 'text/plain' }, body: document.getElementById('characterText').value });
        characterDirty = false;
        document.getElementById('characterNote').textContent = '';
        document.getElementById('characterMessage').textContent = 'saved · the old version is kept next to it as .previous';
        refreshStatus();
    } catch (saveError) {
        document.getElementById('characterMessage').textContent = "couldn't save: " + saveError.message;
    }
});
window.addEventListener('beforeunload', unloadEvent => {
    if (characterDirty) unloadEvent.preventDefault();
});

// ---------- start ----------

(async () => {
    await Promise.all([loadJobs(), refreshStatus(), loadCharacter('b')]);
    const linkedJob = /^#job-(\d+)$/.exec(location.hash);
    if (linkedJob) openJob(Number(linkedJob[1]));
    setInterval(() => {
        loadJobs();
        refreshStatus();
        if (selectedJobId !== null && !detailPanel.hidden && !selectedJobFinished) openJob(selectedJobId);
    }, refreshMilliseconds);
})();

startModelStatusPolling(modelStatus => {
    const modelChip = document.getElementById('modelChip');
    modelChip.dataset.state = modelStatus.state;
    modelChip.textContent = describeModelChip(modelStatus.state, modelStatus.tokensPerSecond);
    modelChip.title = modelStatus.detail || '';
});
