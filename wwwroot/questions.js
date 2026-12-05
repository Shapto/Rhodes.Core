// Chat page: the question card Closure sends with ask_shapto, and the chip for journal entries she brought into a chat.
// Load before rhodes.js: rhodes.js calls addQuestionCard while drawing a chat. Uses addElement from rhodes-common.js,
// and sendMessage / sendButton from rhodes.js when an answer is sent.
'use strict';

/**
 * Draws the card inside her message. An answered card (a later message exists) shows the options greyed out.
 */
function addQuestionCard(closureMessage, questions, isAnswered) {
    const cardElement = addElement(closureMessage.bodyElement, 'div', 'question-card cut');
    const headerLine = addElement(cardElement, 'div', 'question-card-header label');
    addElement(headerLine, 'span', null, questions.length === 1 ? 'A QUESTION FOR YOU' : questions.length + ' QUESTIONS FOR YOU');
    const stateLabel = addElement(headerLine, 'span', 'question-card-state mono', isAnswered ? 'ANSWERED' : 'pick or type, then send');

    const questionStates = questions.map((question, questionIndex) => {
        const questionElement = addElement(cardElement, 'div', 'question');
        const promptLine = addElement(questionElement, 'div', 'question-prompt');
        addElement(promptLine, 'span', 'question-number mono', String(questionIndex + 1));
        addElement(promptLine, 'span', null, question.question);
        if (question.multiSelect) addElement(promptLine, 'span', 'question-hint mono', 'pick any');

        const optionsLine = addElement(questionElement, 'div', 'question-options');
        const questionState = { question, selectedOptions: new Set(), optionButtons: [], freeTextInput: null };
        for (const optionText of question.options) {
            const optionButton = addElement(optionsLine, 'button', 'question-option', optionText);
            optionButton.type = 'button';
            optionButton.setAttribute('aria-pressed', 'false');
            optionButton.disabled = isAnswered;
            optionButton.addEventListener('click', () => toggleOption(questionState, optionText, optionButton));
            questionState.optionButtons.push(optionButton);
        }

        const freeTextInput = addElement(questionElement, 'input', 'question-free-text');
        freeTextInput.type = 'text';
        freeTextInput.placeholder = question.multiSelect ? 'or add your own…' : 'or type your own answer…';
        freeTextInput.setAttribute('aria-label', 'Your own answer to question ' + (questionIndex + 1));
        freeTextInput.disabled = isAnswered;
        freeTextInput.addEventListener('keydown', keyEvent => {
            if (keyEvent.key === 'Enter') {
                keyEvent.preventDefault();
                sendAnswers();
            }
        });
        // Typing an answer to a single-choice question replaces a picked option.
        freeTextInput.addEventListener('input', () => {
            if (!question.multiSelect && freeTextInput.value.trim()) clearSelection(questionState);
        });
        questionState.freeTextInput = freeTextInput;
        return questionState;
    });

    const footerLine = addElement(cardElement, 'div', 'question-card-footer');
    const sendAnswersButton = addElement(footerLine, 'button', 'send cut-small label', 'SEND ANSWERS');
    sendAnswersButton.type = 'button';
    sendAnswersButton.hidden = isAnswered;
    sendAnswersButton.addEventListener('click', sendAnswers);

    function sendAnswers() {
        if (cardElement.classList.contains('answered') || sendButton.disabled) return;
        const answerLines = questionStates.map((questionState, questionIndex) => {
            const pickedText = [...questionState.selectedOptions].join(', ');
            const typedText = questionState.freeTextInput.value.trim();
            const answerText = pickedText && typedText ? pickedText + '; ' + typedText : pickedText || typedText || '(skipped)';
            return (questionIndex + 1) + '. ' + questionState.question.question + ' → ' + answerText;
        });
        if (answerLines.every(answerLine => answerLine.endsWith('→ (skipped)'))) {
            stateLabel.textContent = 'answer at least one first';
            return;
        }
        markAnswered();
        sendMessage(answerLines.join('\n'), [], null);
    }

    function markAnswered() {
        cardElement.classList.add('answered');
        stateLabel.textContent = 'ANSWERED';
        sendAnswersButton.hidden = true;
        for (const questionState of questionStates) {
            questionState.optionButtons.forEach(optionButton => { optionButton.disabled = true; });
            questionState.freeTextInput.disabled = true;
        }
    }

    cardElement.markAnswered = markAnswered;
    if (isAnswered) cardElement.classList.add('answered');
    return cardElement;
}

function toggleOption(questionState, optionText, optionButton) {
    const wasSelected = questionState.selectedOptions.has(optionText);
    if (!questionState.question.multiSelect) {
        clearSelection(questionState);
        questionState.freeTextInput.value = '';
    }
    if (wasSelected) {
        questionState.selectedOptions.delete(optionText);
        optionButton.setAttribute('aria-pressed', 'false');
    } else {
        questionState.selectedOptions.add(optionText);
        optionButton.setAttribute('aria-pressed', 'true');
    }
}

function clearSelection(questionState) {
    questionState.selectedOptions.clear();
    questionState.optionButtons.forEach(optionButton => optionButton.setAttribute('aria-pressed', 'false'));
}

/**
 * Typing a normal message instead of using the card also answers it, so open cards close when any message is sent.
 */
function closeOpenQuestionCards() {
    document.querySelectorAll('.question-card:not(.answered)').forEach(cardElement => cardElement.markAnswered());
}

function addJournalChip(closureMessage, entryText) {
    const chipElement = createElementBefore(closureMessage.workedDetails, 'span', 'memory-chip journal-chip');
    addElement(chipElement, 'span', 'dot', '● ');
    chipElement.appendChild(document.createTextNode('FROM HER JOURNAL · ' + (entryText.length > 90 ? entryText.slice(0, 90) + '…' : entryText)));
    chipElement.title = entryText;
}

// ---------- memory changes ----------

/**
 * Reads a successful update_memory / forget_memory result ("Changed (change 12). …\nNow reads: …" or
 * "Forgot (change 12). …\nIt read: …"). Null for errors and anything else.
 */
function parseMemoryChange(toolName, resultText) {
    if (toolName !== 'update_memory' && toolName !== 'forget_memory') return null;
    const changeMatch = /^(?:Changed|Forgot) \(change (\d+)\)/.exec(String(resultText || ''));
    if (!changeMatch) return null;
    const textMatch = /\n(?:Now reads|It read): ([\s\S]*)$/.exec(resultText);
    return { changeId: changeMatch[1], isForget: toolName === 'forget_memory', memoryText: textMatch ? textMatch[1] : '' };
}

/**
 * A chip for a memory she changed or forgot, with UNDO, so a wrong change is noticed and reverted on the spot.
 * The core refuses an undo that no longer fits (already undone, or the memory was changed again since) and says why.
 */
function addMemoryChangeChip(closureMessage, memoryChange) {
    const chipElement = createElementBefore(closureMessage.workedDetails, 'span', 'memory-chip memory-change-chip');
    addElement(chipElement, 'span', 'dot', '● ');
    const labelText = memoryChange.isForget ? 'FORGOT · ' : 'CHANGED MEMORY · ';
    const shownText = memoryChange.memoryText.length > 90 ? memoryChange.memoryText.slice(0, 90) + '…' : memoryChange.memoryText;
    const textElement = addElement(chipElement, 'span', null, labelText + shownText);
    chipElement.title = memoryChange.memoryText;
    const undoButton = addElement(chipElement, 'button', 'memory-undo mono', 'UNDO');
    undoButton.type = 'button';
    undoButton.title = memoryChange.isForget ? 'Bring this memory back' : 'Put the old memory back and drop this one';
    undoButton.addEventListener('click', async () => {
        undoButton.disabled = true;
        try {
            const response = await fetch('/memory/changes/' + encodeURIComponent(memoryChange.changeId) + '/undo', { method: 'POST' });
            if (response.ok) {
                textElement.textContent = 'UNDONE · ' + shownText;
                chipElement.classList.add('undone');
                undoButton.remove();
                return;
            }
            const reasonText = (await response.text()).replace(/^"|"$/g, '');
            undoButton.textContent = 'CAN\'T UNDO';
            undoButton.title = reasonText || 'The core refused the undo.';
        } catch {
            undoButton.disabled = false;
            undoButton.title = "Couldn't reach the core. Try again.";
        }
    });
    return chipElement;
}

// ---------- approval cards ----------

const approvalCategoryLabels = { web: 'WEB', write: 'FILES', command: 'COMMAND', memory: 'MEMORY' };

/**
 * A tool waiting for Shapto's OK. The turn is paused on the core until a button is pressed (or 10 minutes pass, which counts as deny).
 */
function addApprovalCard(closureMessage, approval, beforeElement) {
    const cardElement = beforeElement ? createElementBefore(beforeElement, 'div', 'approval-card cut') : addElement(closureMessage.bodyElement, 'div', 'approval-card cut');
    cardElement.dataset.category = approval.category;
    cardElement.dataset.approvalId = approval.id;
    const headerLine = addElement(cardElement, 'div', 'question-card-header label');
    addElement(headerLine, 'span', null, 'NEEDS YOUR OK · ' + (approvalCategoryLabels[approval.category] || approval.category.toUpperCase()));
    const stateLabel = addElement(headerLine, 'span', 'question-card-state mono', 'she is waiting');
    addElement(cardElement, 'div', 'approval-title', approval.title);

    const detailElement = addElement(cardElement, 'pre', 'approval-detail');
    // File diffs number their lines ("+ 12"); a memory change is just "- old text" and "+ new text".
    const addedPattern = approval.category === 'memory' ? /^\+ / : /^\+\s*\d/;
    const removedPattern = approval.category === 'memory' ? /^- / : /^-\s*\d/;
    for (const detailLine of approval.detail.split('\n')) {
        const lineClass = addedPattern.test(detailLine) ? 'added' : removedPattern.test(detailLine) ? 'removed' : null;
        addElement(detailElement, 'span', lineClass, detailLine + '\n');
    }

    const buttonsLine = addElement(cardElement, 'div', 'approval-buttons');
    const decisions = [
        { decision: 'once', label: 'ALLOW ONCE', className: 'send cut-small label' },
        { decision: 'always', label: 'ALWAYS ALLOW ' + approval.alwaysLabel, className: 'turn-action approval-always' },
        { decision: 'deny', label: 'DENY', className: 'turn-action danger' },
    ];
    const buttons = decisions.map(({ decision, label, className }) => {
        const decisionButton = addElement(buttonsLine, 'button', className, label);
        decisionButton.type = 'button';
        decisionButton.addEventListener('click', () => answerApproval(decision, label));
        return decisionButton;
    });

    async function answerApproval(decision, label) {
        buttons.forEach(decisionButton => { decisionButton.disabled = true; });
        try {
            const response = await fetch('/approvals/' + encodeURIComponent(approval.id), {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ decision }),
            });
            stateLabel.textContent = response.ok ? (decision === 'deny' ? 'DENIED' : decision === 'always' ? 'ALWAYS ALLOWED' : 'ALLOWED') : 'no longer waiting';
        } catch {
            stateLabel.textContent = "couldn't reach the core";
            buttons.forEach(decisionButton => { decisionButton.disabled = false; });
            return;
        }
        cardElement.classList.add('answered');
        cardElement.dataset.decision = decision;
    }

    return cardElement;
}

/**
 * Nobody answered the card in time: she carried on without it, and was told Shapto is away rather than that he said no.
 */
function markApprovalTimedOut(closureMessage, approvalId) {
    const cardElement = closureMessage.bodyElement.querySelector('.approval-card[data-approval-id="' + CSS.escape(approvalId) + '"]');
    if (!cardElement || cardElement.classList.contains('answered')) return;
    cardElement.querySelectorAll('.approval-buttons button').forEach(decisionButton => { decisionButton.disabled = true; });
    cardElement.querySelector('.question-card-state').textContent = 'TIMED OUT · she carried on without it';
    cardElement.classList.add('answered');
    cardElement.dataset.decision = 'timeout';
}

// ---------- pins ----------

/**
 * A PIN button by the name of one of Shapto's messages or one of her answers. Pinned messages are kept word for word
 * when the chat is compacted.
 */
function addPinButton(messageElement, conversationId, messageIndex, isPinned) {
    const nameLine = messageElement.querySelector('.message-body > div');
    if (!nameLine || !conversationId || messageIndex === undefined || messageIndex === null || nameLine.querySelector('.pin-button')) return;
    const pinButton = addElement(nameLine, 'button', 'pin-button mono');
    pinButton.type = 'button';
    let pinned = Boolean(isPinned);
    function showPinState() {
        pinButton.textContent = pinned ? 'PINNED' : 'PIN';
        pinButton.title = pinned ? 'Kept word for word when the chat is compacted · click to unpin' : 'Keep this word for word when the chat is compacted';
        pinButton.setAttribute('aria-pressed', String(pinned));
        messageElement.classList.toggle('pinned', pinned);
    }
    showPinState();
    pinButton.addEventListener('click', async () => {
        pinButton.disabled = true;
        try {
            const response = await fetch('/chats/' + encodeURIComponent(conversationId) + '/messages/' + messageIndex + '/pin', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ pinned: !pinned }),
            });
            if (!response.ok) throw new Error(await readErrorText(response));
            pinned = !pinned;
            showPinState();
        } catch (pinError) {
            await showNotice("COULDN'T PIN", pinError.message);
        } finally {
            pinButton.disabled = false;
        }
    });
}