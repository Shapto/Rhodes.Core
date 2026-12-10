// Rhodes chat page: work that runs without a chat stream of its own. Closure B's jobs and trigger wakes ask for approval
// through the pending list (GET /approvals/pending, via /background); their cards show here with the usual buttons, also while
// Closure is mid-reply. Finished jobs get a notice that stays until you dismiss it (on the core, so it's gone in every tab):
// a goal that finished overnight is still waiting in the morning. Closure reads the report herself in your next message.
// Needs rhodes-common.js and questions.js (addApprovalCard) loaded first.
'use strict';

const backgroundPollMilliseconds = 4000;
const backgroundAreaElement = document.getElementById('backgroundArea');
// addApprovalCard wants a message to put the card in; the background area stands in for one.
const backgroundCardHolder = { bodyElement: backgroundAreaElement };
async function markJobNoticeSeen(jobId) {
    try {
        await fetch('/jobs/' + encodeURIComponent(jobId) + '/seen', { method: 'POST' });
    } catch {
        // The core is away; the notice comes back on the next poll and can be dismissed again.
    }
}

function formatFinishedAt(finishedAtText) {
    const finishedAt = new Date(finishedAtText);
    if (Number.isNaN(finishedAt.getTime())) return '';
    const sameDay = finishedAt.toDateString() === new Date().toDateString();
    const timeText = finishedAt.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
    return sameDay ? timeText : finishedAt.toLocaleDateString([], { month: 'short', day: 'numeric' }) + ' ' + timeText;
}

function showPendingApprovals(pendingApprovals) {
    const waitingIds = new Set(pendingApprovals.map(approval => approval.id));
    for (const approval of pendingApprovals) {
        // A card that's already on the page (here or in a reply) isn't added twice.
        if (document.querySelector('.approval-card[data-approval-id="' + CSS.escape(approval.id) + '"]')) continue;
        const cardElement = addApprovalCard(backgroundCardHolder, approval, null);
        cardElement.classList.add('background-card');
        announceReplyIfHidden('Needs your OK: ' + approval.title);
    }

    // Answered somewhere else (Discord, another tab) or timed out: unanswered cards here go away.
    for (const cardElement of backgroundAreaElement.querySelectorAll('.approval-card')) {
        if (!waitingIds.has(cardElement.dataset.approvalId) && !cardElement.classList.contains('answered')) cardElement.remove();
        else if (cardElement.classList.contains('answered') && !cardElement.dataset.fading) {
            cardElement.dataset.fading = 'true';
            setTimeout(() => cardElement.remove(), 4000);
        }
    }
}

function showFinishedJobs(unseenJobs) {
    const unseenIds = new Set(unseenJobs.map(unseenJob => String(unseenJob.id)));
    // Dismissed somewhere else (another tab, another device): the notice goes here too.
    for (const noticeElement of backgroundAreaElement.querySelectorAll('.job-notice')) {
        if (!unseenIds.has(noticeElement.dataset.jobId)) noticeElement.remove();
    }

    for (const finishedJob of unseenJobs) {
        if (backgroundAreaElement.querySelector('[data-job-id="' + finishedJob.id + '"]')) continue;
        const noticeElement = addElement(backgroundAreaElement, 'div', 'job-notice mono');
        noticeElement.dataset.jobId = finishedJob.id;
        if (finishedJob.status !== 'done') noticeElement.classList.add('job-notice-unfinished');
        addElement(noticeElement, 'span', 'dot', '● ');
        const statusText = finishedJob.status === 'done' ? 'FINISHED' : finishedJob.status.toUpperCase();
        const detailParts = [];
        if (finishedJob.outcome) detailParts.push(finishedJob.outcome);
        if (finishedJob.kind !== 'job' && finishedJob.goalRounds > 0) detailParts.push(finishedJob.goalRounds + (finishedJob.goalRounds === 1 ? ' round' : ' rounds'));
        const finishedAtText = formatFinishedAt(finishedJob.finishedAt);
        if (finishedAtText) detailParts.push('at ' + finishedAtText);
        addElement(noticeElement, 'span', null, 'CLOSURE B ' + statusText + ' · #' + finishedJob.id + ' ' + finishedJob.title + (detailParts.length > 0 ? ' · ' + detailParts.join(' · ') : '') + ' · she reads it with your next message');
        announceReplyIfHidden('Closure B ' + statusText.toLowerCase() + ': ' + finishedJob.title);
        const linkElement = addElement(noticeElement, 'a', 'job-notice-link', 'OPEN');
        linkElement.href = 'agents.html#job-' + finishedJob.id;
        const dismissButton = addElement(noticeElement, 'button', 'job-notice-dismiss', '×');
        dismissButton.type = 'button';
        dismissButton.setAttribute('aria-label', 'Dismiss');
        dismissButton.addEventListener('click', () => {
            markJobNoticeSeen(finishedJob.id);
            noticeElement.remove();
        });
    }
}

async function pollBackground() {
    try {
        const response = await fetch('/background?finishedWithinMinutes=60', { cache: 'no-store' });
        if (!response.ok) return;
        const backgroundState = await response.json();
        showPendingApprovals(backgroundState.approvals || []);
        showFinishedJobs(backgroundState.unseenJobs || []);
    } catch {
        // The core is away; the model chip already says so.
    }
}

pollBackground();
setInterval(pollBackground, backgroundPollMilliseconds);
