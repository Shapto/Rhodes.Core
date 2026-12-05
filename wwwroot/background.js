// Rhodes chat page: work that runs without a chat stream of its own. Closure B's jobs and trigger wakes ask for approval
// through the pending list (GET /approvals/pending, via /background); their cards show here with the usual buttons, also while
// Closure is mid-reply. Finished jobs get a short notice: Closure reads the report herself in your next message.
// Needs rhodes-common.js and questions.js (addApprovalCard) loaded first.
'use strict';

const backgroundPollMilliseconds = 4000;
const backgroundAreaElement = document.getElementById('backgroundArea');
// addApprovalCard wants a message to put the card in; the background area stands in for one.
const backgroundCardHolder = { bodyElement: backgroundAreaElement };
const seenJobNoticesKey = 'rhodes.seenJobNotices';

function readSeenJobNotices() {
    try {
        return new Set(JSON.parse(readStorage(seenJobNoticesKey) || '[]'));
    } catch {
        return new Set();
    }
}

function markJobNoticeSeen(jobId) {
    const seenJobIds = readSeenJobNotices();
    seenJobIds.add(jobId);
    writeStorage(seenJobNoticesKey, JSON.stringify([...seenJobIds].slice(-50)));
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

function showFinishedJobs(finishedJobs) {
    const seenJobIds = readSeenJobNotices();
    for (const finishedJob of finishedJobs) {
        if (seenJobIds.has(finishedJob.id) || backgroundAreaElement.querySelector('[data-job-id="' + finishedJob.id + '"]')) continue;
        const noticeElement = addElement(backgroundAreaElement, 'div', 'job-notice mono');
        noticeElement.dataset.jobId = finishedJob.id;
        addElement(noticeElement, 'span', 'dot', '● ');
        const statusText = finishedJob.status === 'done' ? 'FINISHED' : finishedJob.status.toUpperCase();
        addElement(noticeElement, 'span', null, 'CLOSURE B ' + statusText + ' · #' + finishedJob.id + ' ' + finishedJob.title + (finishedJob.outcome ? ' · ' + finishedJob.outcome : '') + ' · she reads it with your next message');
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
        showFinishedJobs(backgroundState.finishedJobs || []);
    } catch {
        // The core is away; the model chip already says so.
    }
}

pollBackground();
setInterval(pollBackground, backgroundPollMilliseconds);
