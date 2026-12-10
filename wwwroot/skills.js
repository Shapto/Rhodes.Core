// Rhodes Skills page: skill changes the background review proposed (accept, edit then accept, or reject), her skills with
// an editor for Shapto's own changes, and the review's status.
// Needs rhodes-common.js loaded first (addElement, readErrorText, showDialog, showNotice, formatAge, startModelStatusPolling).
'use strict';

const refreshMilliseconds = 15000;

const proposalListElement = document.getElementById('proposalList');
const skillListElement = document.getElementById('skillList');
const editorPanel = document.getElementById('editorPanel');

let editingSkillName = null;
let shownProposalKey = null;

async function fetchJson(url, options) {
    const response = await fetch(url, options);
    if (!response.ok) throw new Error(await readErrorText(response));
    const responseText = await response.text();
    return responseText ? JSON.parse(responseText) : null;
}

function showEditorMessage(text, isError) {
    const messageElement = document.getElementById('editorMessage');
    messageElement.hidden = !text;
    messageElement.textContent = text || '';
    messageElement.classList.toggle('error', Boolean(isError));
}

// ---------- proposals ----------

function addComparePane(compareElement, label, text) {
    const paneElement = addElement(compareElement, 'div', null);
    addElement(paneElement, 'span', 'skill-compare-label mono', label);
    addElement(paneElement, 'pre', null, text);
}

function createProposalCard(proposal) {
    const cardElement = document.createElement('article');
    cardElement.className = 'skill-proposal';
    cardElement.dataset.action = proposal.action;
    const topLine = addElement(cardElement, 'div', 'memory-top');
    addElement(topLine, 'span', 'proposal-kind', proposal.action === 'create' ? 'NEW SKILL' : 'UPDATE');
    addElement(topLine, 'span', 'trigger-name mono', proposal.name);
    addElement(topLine, 'span', 'mono bench-meta', formatAge(proposal.createdAt) + ' · ' + proposal.source + (proposal.revisedAt ? ' · fixed from check ' + formatAge(proposal.revisedAt) : ''));
    addElement(cardElement, 'div', 'skill-description', proposal.description);
    if (proposal.reason) addElement(cardElement, 'p', 'skill-proposal-reason', 'Why: ' + proposal.reason);

    const compareElement = addElement(cardElement, 'div', 'skill-compare' + (proposal.currentContent ? '' : ' single'));
    if (proposal.currentContent) addComparePane(compareElement, 'NOW', proposal.currentContent);
    addComparePane(compareElement, proposal.currentContent ? 'PROPOSED' : 'THE NEW SKILL', proposal.content);

    const editArea = addElement(cardElement, 'textarea', 'memory-search');
    editArea.value = proposal.content;
    editArea.hidden = true;
    editArea.spellcheck = false;

    const actionsLine = addElement(cardElement, 'div', 'memory-actions');
    const acceptButton = addElement(actionsLine, 'button', 'send cut-small label', 'ACCEPT');
    acceptButton.type = 'button';
    const editButton = addElement(actionsLine, 'button', 'turn-action', 'EDIT FIRST');
    editButton.type = 'button';
    const rejectButton = addElement(actionsLine, 'button', 'turn-action', 'REJECT');
    rejectButton.type = 'button';
    const verifyButton = addElement(actionsLine, 'button', 'turn-action', proposal.verification ? 'VERIFY AGAIN' : 'VERIFY');
    verifyButton.type = 'button';
    verifyButton.title = 'A second look: checks the skill against the chat it came from, flags risky rules and paths that don\'t exist';
    const verificationElement = addElement(cardElement, 'div', 'skill-verification');
    verificationElement.hidden = !proposal.verification;
    if (proposal.verification) showVerification(verificationElement, proposal);

    editButton.addEventListener('click', () => {
        editArea.hidden = false;
        compareElement.hidden = true;
        editButton.hidden = true;
        acceptButton.textContent = 'ACCEPT MY VERSION';
        editArea.focus();
    });
    acceptButton.addEventListener('click', () => decideProposal(proposal, 'accept', editArea.hidden ? null : editArea.value, cardElement));
    rejectButton.addEventListener('click', () => decideProposal(proposal, 'reject', null, cardElement));
    verifyButton.addEventListener('click', () => verifyProposal(proposal, verifyButton, verificationElement));
    return cardElement;
}

async function decideProposal(proposal, decision, editedContent, cardElement) {
    cardElement.querySelectorAll('button').forEach(button => { button.disabled = true; });
    try {
        await fetchJson('/skills/proposals/' + encodeURIComponent(proposal.id), {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ decision, content: editedContent }),
        });
    } catch (decideError) {
        cardElement.querySelectorAll('button').forEach(button => { button.disabled = false; });
        await showNotice("COULDN'T SAVE IT", decideError.message);
        return;
    }
    cardElement.remove();
    shownProposalKey = null;
    loadSkills();
}

// ---------- VERIFY ----------

const verificationKindLabels = { supported: 'BACKED UP', unsupported: 'NOT BACKED UP', risky: 'RISKY', scope: 'SCOPE', duplicate: 'OVERLAP' };

function showVerification(verificationElement, proposal) {
    const verification = proposal.verification;
    verificationElement.hidden = false;
    verificationElement.replaceChildren();
    verificationElement.dataset.verdict = verification.verdict;
    const headLine = addElement(verificationElement, 'div', 'memory-top');
    addElement(headLine, 'span', 'skill-verdict', verification.verdict.toUpperCase());
    addElement(headLine, 'span', 'mono bench-meta', 'checked ' + formatAge(verification.checkedAt) + ' · ' + verification.sourceNote);
    addElement(verificationElement, 'p', 'skill-verification-summary', verification.summary);
    if (verification.findings.length > 0) {
        const findingList = addElement(verificationElement, 'ul', 'skill-findings');
        for (const finding of verification.findings) {
            const findingItem = addElement(findingList, 'li', null);
            findingItem.dataset.kind = finding.kind;
            addElement(findingItem, 'span', 'skill-finding-kind mono', verificationKindLabels[finding.kind] || finding.kind.toUpperCase());
            addElement(findingItem, 'span', null, finding.text);
        }
    }
    if (verification.missingPaths.length > 0) {
        addElement(verificationElement, 'p', 'skill-missing-paths mono', 'Not found on this laptop or on haven: ' + verification.missingPaths.join(', '));
    }
    const needsFix = verification.verdict !== 'looks right' || verification.findings.some(finding => finding.kind !== 'supported');
    if (needsFix) {
        const fixLine = addElement(verificationElement, 'div', 'memory-actions');
        const fixButton = addElement(fixLine, 'button', 'turn-action', 'FIX FROM CHECK');
        fixButton.type = 'button';
        fixButton.title = 'Rewrites the proposal from these findings. The rewrite waits here for you; VERIFY it again before accepting.';
        fixButton.addEventListener('click', () => reviseProposal(proposal, fixButton));
    }
}

async function reviseProposal(proposal, fixButton) {
    fixButton.disabled = true;
    fixButton.textContent = 'REWRITING…';
    try {
        await fetchJson('/skills/proposals/' + encodeURIComponent(proposal.id) + '/revise', { method: 'POST' });
    } catch (reviseError) {
        fixButton.disabled = false;
        fixButton.textContent = 'FIX FROM CHECK';
        await showNotice("COULDN'T FIX IT", reviseError.message);
        return;
    }
    shownProposalKey = null;
    loadSkills();
}

async function verifyProposal(proposal, verifyButton, verificationElement) {
    verifyButton.disabled = true;
    verifyButton.textContent = 'CHECKING…';
    try {
        const verification = await fetchJson('/skills/proposals/' + encodeURIComponent(proposal.id) + '/verify', { method: 'POST' });
        proposal.verification = verification;
        showVerification(verificationElement, proposal);
    } catch (verifyError) {
        await showNotice("COULDN'T CHECK IT", verifyError.message);
    } finally {
        verifyButton.disabled = false;
        verifyButton.textContent = proposal.verification ? 'VERIFY AGAIN' : 'VERIFY';
    }
}

// ---------- the skill list and editor ----------

function createSkillRow(skill) {
    const rowElement = document.createElement('article');
    rowElement.className = 'trigger-row-item skill-row-item';
    rowElement.setAttribute('role', 'listitem');
    rowElement.tabIndex = 0;
    const topLine = addElement(rowElement, 'div', 'memory-top');
    addElement(topLine, 'span', 'trigger-name mono', skill.name);
    const useText = skill.views === 0 ? 'not read yet' : 'read ' + skill.views + '×' + (skill.lastViewedAt ? ', last ' + formatAge(skill.lastViewedAt) : '');
    addElement(topLine, 'span', 'mono trigger-meta', useText + ' · changed ' + formatAge(skill.updatedAt));
    addElement(rowElement, 'div', 'skill-description', skill.description || '(no description)');
    if (skill.supportFiles.length > 0) addElement(rowElement, 'div', 'mono trigger-meta', 'files: ' + skill.supportFiles.join(', '));
    rowElement.addEventListener('click', () => openEditor(skill.name));
    rowElement.addEventListener('keydown', keyEvent => { if (keyEvent.key === 'Enter') openEditor(skill.name); });
    return rowElement;
}

async function openEditor(skillName) {
    showEditorMessage('');
    editingSkillName = skillName;
    const nameInput = document.getElementById('nameInput');
    const filesNote = document.getElementById('filesNote');
    if (skillName) {
        let skill;
        try {
            skill = await fetchJson('/skills/' + encodeURIComponent(skillName));
        } catch (loadError) {
            await showNotice("COULDN'T OPEN IT", loadError.message);
            return;
        }
        document.getElementById('editorHeading').textContent = 'EDIT · ' + skillName.toUpperCase();
        nameInput.value = skillName;
        nameInput.disabled = true;
        document.getElementById('descriptionInput').value = skill.description;
        document.getElementById('contentInput').value = skill.content;
        filesNote.hidden = skill.files.length === 0;
        filesNote.textContent = 'Extra files (edit them in Data/skills/' + skillName + '): ' + skill.files.join(', ');
    } else {
        document.getElementById('editorHeading').textContent = 'NEW SKILL';
        nameInput.value = '';
        nameInput.disabled = false;
        document.getElementById('descriptionInput').value = '';
        document.getElementById('contentInput').value = '';
        filesNote.hidden = true;
    }
    document.getElementById('archiveButton').hidden = !skillName;
    editorPanel.hidden = false;
    editorPanel.scrollIntoView({ behavior: 'smooth', block: 'start' });
    (skillName ? document.getElementById('contentInput') : nameInput).focus();
}

async function saveEditor() {
    const skillName = (editingSkillName || document.getElementById('nameInput').value).trim().toLowerCase();
    if (!skillName) {
        showEditorMessage('Give it a name first.', true);
        return;
    }
    try {
        await fetchJson('/skills/' + encodeURIComponent(skillName), {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ description: document.getElementById('descriptionInput').value.trim(), content: document.getElementById('contentInput').value }),
        });
    } catch (saveError) {
        showEditorMessage("Couldn't save: " + saveError.message, true);
        return;
    }
    editingSkillName = skillName;
    document.getElementById('nameInput').disabled = true;
    document.getElementById('archiveButton').hidden = false;
    document.getElementById('editorHeading').textContent = 'EDIT · ' + skillName.toUpperCase();
    showEditorMessage('Saved. She sees it from her next message.');
    loadSkills();
}

async function archiveEditingSkill() {
    if (!editingSkillName) return;
    const confirmed = await showDialog({ title: 'ARCHIVE ' + editingSkillName.toUpperCase() + '?', message: 'It leaves her skills list and moves to Data/skills/.archive. Nothing is deleted.', confirmText: 'ARCHIVE', cancelText: 'CANCEL', danger: true });
    if (!confirmed) return;
    try {
        await fetchJson('/skills/' + encodeURIComponent(editingSkillName) + '/archive', { method: 'POST' });
    } catch (archiveError) {
        await showNotice("COULDN'T ARCHIVE IT", archiveError.message);
        return;
    }
    editorPanel.hidden = true;
    editingSkillName = null;
    loadSkills();
}

// ---------- loading ----------

function showReviewStatus(review) {
    const statusElement = document.getElementById('reviewStatus');
    const rows = [
        ['STATE', !review.enabled ? 'off (Skills:BackgroundReview)' : review.running ? review.progress || 'reviewing…' : 'waiting for a quiet stretch'],
        ['LAST RUN', review.lastRunAt ? formatAge(review.lastRunAt) + (review.lastOutcome ? ' · ' + review.lastOutcome : '') : 'not yet'],
    ];
    if (review.lastError) rows.push(['LAST ERROR', review.lastError]);
    statusElement.replaceChildren();
    for (const [label, value] of rows) {
        addElement(statusElement, 'dt', null, label);
        addElement(statusElement, 'dd', null, value);
    }
    document.getElementById('reviewButton').disabled = review.running;
}

async function loadSkills() {
    let skillsData;
    try {
        skillsData = await fetchJson('/skills');
    } catch (loadError) {
        document.getElementById('skillsNote').textContent = "can't reach the core";
        return;
    }

    document.getElementById('skillsNote').textContent = skillsData.skills.length + (skillsData.skills.length === 1 ? ' skill' : ' skills');
    const skillsFragment = document.createDocumentFragment();
    for (const skill of skillsData.skills) skillsFragment.appendChild(createSkillRow(skill));
    if (skillsData.skills.length === 0) addElement(skillsFragment, 'span', 'readout-empty', 'none yet: she proposes them from her work, or write one with NEW SKILL');
    skillListElement.replaceChildren(skillsFragment);

    // An open proposal card the user is editing isn't replaced under them.
    const isEditingProposal = [...proposalListElement.querySelectorAll('textarea')].some(editArea => !editArea.hidden);
    document.getElementById('proposalsNote').textContent = skillsData.proposals.length === 0 ? 'nothing waiting' : skillsData.proposals.length + ' waiting';
    document.getElementById('proposalsPanel').classList.toggle('accent', skillsData.proposals.length > 0);
    const proposalKey = skillsData.proposals.map(proposal => proposal.id + ':' + (proposal.verification ? proposal.verification.checkedAt : '') + ':' + (proposal.revisedAt || '')).join(',');
    if (!isEditingProposal && proposalKey !== shownProposalKey) {
        shownProposalKey = proposalKey;
        const proposalsFragment = document.createDocumentFragment();
        for (const proposal of skillsData.proposals) proposalsFragment.appendChild(createProposalCard(proposal));
        if (skillsData.proposals.length === 0) addElement(proposalsFragment, 'span', 'readout-empty', 'no changes waiting for you');
        proposalListElement.replaceChildren(proposalsFragment);
    }
    showReviewStatus(skillsData.review);
}

document.getElementById('newSkillButton').addEventListener('click', () => openEditor(null));
document.getElementById('saveButton').addEventListener('click', saveEditor);
document.getElementById('closeButton').addEventListener('click', () => { editorPanel.hidden = true; editingSkillName = null; });
document.getElementById('archiveButton').addEventListener('click', archiveEditingSkill);
document.getElementById('reviewButton').addEventListener('click', async () => {
    try {
        await fetchJson('/skills/review/run', { method: 'POST' });
    } catch (startError) {
        await showNotice("COULDN'T START IT", startError.message);
        return;
    }
    await showNotice('REVIEW QUEUED', 'She looks over recent chats within a minute (a chat goes first). New proposals show up here.');
});

loadSkills();
setInterval(loadSkills, refreshMilliseconds);

startModelStatusPolling(modelStatus => {
    const modelChip = document.getElementById('modelChip');
    modelChip.dataset.state = modelStatus.state;
    modelChip.textContent = describeModelChip(modelStatus.state, modelStatus.tokensPerSecond);
    modelChip.title = modelStatus.detail || '';
});
