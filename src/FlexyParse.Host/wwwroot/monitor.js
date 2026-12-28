const byId = id => document.getElementById(id);

async function refresh() {
    const message = byId('update');
    try {
        const response = await fetch('/monitor/status', { cache: 'no-store', signal: AbortSignal.timeout(10000) });
        if (!response.ok) throw new Error('Status unavailable');
        const data = await response.json();
        const active = data.documents.filter(item => item.status === 'processing').length;
        byId('started').textContent = `Since startup: ${new Date(data.startedAt).toLocaleString('en-US')}`;
        byId('processed').textContent = data.processedDocuments;
        byId('failed').textContent = data.failedDocuments;
        byId('active').textContent = active;
        byId('queued').textContent = data.documents.length - active;
        byId('sources').hidden = !data.pendingSources;
        byId('sources').textContent = `Background requests preparing sources: ${data.pendingSources}`;
        const rows = byId('documents');
        rows.replaceChildren();
        for (const item of data.documents) {
            const row = rows.insertRow();
            row.insertCell().textContent = item.fileName;
            row.insertCell().textContent = item.status === 'processing' ? 'Processing' : 'Queued';
            row.insertCell().textContent = new Date(item.since).toLocaleTimeString('en-US');
        }
        byId('empty').hidden = data.documents.length > 0 || data.pendingSources > 0;
        message.classList.remove('error');
        message.textContent = `Updated at ${new Date().toLocaleTimeString('en-US')} · every 2 seconds`;
    } catch {
        message.classList.add('error');
        message.textContent = 'Unable to refresh data. Retrying in 2 seconds.';
    }
    setTimeout(refresh, 2000);
}

refresh();
