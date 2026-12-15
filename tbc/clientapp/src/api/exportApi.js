const base = '/api/exports';
async function check(response) {
    if (!response.ok) {
        const body = await response.json().catch(() => ({}));
        throw new Error(body.error || body.title || `HTTP ${response.status}`);
    }
    return response;
}

export async function exportTargets(signal) {
    return (await check(await fetch(`${base}/targets`, { signal, cache: 'no-store' }))).json();
}

// Deliberately whitelist the request fields. Never transmit the hosted token,
// arbitrary C# source, Dockerfile, or build command to the export endpoint.
export async function createExport({ name, target, adminId, schema }, key) {
    const response = await check(await fetch(base, {
        method: 'POST', headers: { 'Content-Type': 'application/json', 'X-TBC-Operation-Id': key },
        body: JSON.stringify({ name, target, adminId, schema })
    }));
    if (response.status !== 202) throw new Error(`Ожидался HTTP 202, получен ${response.status}`);
    return response.json();
}

export async function getExportStatus(id, signal) {
    const response = await fetch(`${base}/${id}`, { signal, cache: 'no-store' });
    if (response.status === 404) return null;
    return (await check(response)).json();
}

export async function releaseExport(id) {
    await check(await fetch(`${base}/${id}`, { method: 'DELETE' }));
}

export const exportDownloadUrl = id => `${base}/${id}/download`;
