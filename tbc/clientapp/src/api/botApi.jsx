const BASE = '/api/bots';

async function checkResponse(res) {
    if (!res.ok) {
        const err = await res.json().catch(() => ({}));
        throw new Error(err.error || err.title || res.statusText || `HTTP ${res.status}`);
    }
    return res;
}

async function acceptBuild(url, data) {
    const res = await checkResponse(await fetch(url, {
        method: 'POST',
        ...(data === undefined ? {} : {
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(data)
        })
    }));
    if (res.status !== 202) throw new Error(`Ожидался HTTP 202, получен ${res.status}`);
    return res.json(); // BotBuildJobDto, not a deployed BotDto
}

export async function listBots(signal) {
    return (await checkResponse(await fetch(BASE, { signal, cache: 'no-store' }))).json();
}

export function createBot(data) {
    return acceptBuild(BASE, data);
}

export async function deleteBot(id, operationId) {
    await checkResponse(await fetch(`${BASE}/${id}`, { method: 'DELETE',
        ...(operationId ? { headers: { 'X-TBC-Operation-Id': operationId } } : {}) }));
}

export async function updateBot(id, { name, telegramToken, adminId }) {
    return (await checkResponse(await fetch(`${BASE}/${id}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ name, telegramToken, adminId })
    }))).json();
}

export async function getBot(id) {
    return (await checkResponse(await fetch(`${BASE}/${id}`, { cache: 'no-store' }))).json();
}

export function startBot(id) {
    return acceptBuild(`${BASE}/${id}/start`);
}

export async function stopBot(id, operationId) {
    await checkResponse(await fetch(`${BASE}/${id}/stop`, { method: 'POST',
        ...(operationId ? { headers: { 'X-TBC-Operation-Id': operationId } } : {}) }));
}

// A new schema and its job are submitted in one HTTP request. An existing
// version can instead be selected by schemaId; do not send both.
export function rebuildBot(id, { name, telegramToken, adminId, schema, schemaId }) {
    return acceptBuild(`${BASE}/${id}/rebuild`, { name, telegramToken, adminId, schema, schemaId });
}

export async function getBuildJob(botId, jobId, signal) {
    return (await checkResponse(await fetch(`${BASE}/${botId}/build-jobs/${jobId}`,
        { signal, cache: 'no-store' }))).json();
}
