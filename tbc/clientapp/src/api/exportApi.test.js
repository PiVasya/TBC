import { createExport, exportDownloadUrl, getExportStatus } from './exportApi';

afterEach(() => { delete global.fetch; });

test('export submits only the graph and target, never the existing Telegram token or custom code', async () => {
    global.fetch = jest.fn().mockResolvedValue({ ok: true, status: 202, json: async () => ({ id: 'key' }) });
    const schema = { nodes: [], edges: [] };
    await createExport({ name: 'Bot', target: 'linux-x64', adminId: '', schema,
        telegramToken: 'secret', botCode: 'custom source', botDocker: 'custom Dockerfile' }, 'key');
    const [url, options] = global.fetch.mock.calls[0];
    expect(url).toBe('/api/exports');
    expect(options.headers['X-TBC-Operation-Id']).toBe('key');
    expect(JSON.parse(options.body)).toEqual({ name: 'Bot', target: 'linux-x64', adminId: '', schema });
    expect(exportDownloadUrl('key')).toBe('/api/exports/key/download');
});

test('expired export is unavailable, not a successful download', async () => {
    global.fetch = jest.fn().mockResolvedValue({ ok: false, status: 404 });
    expect(await getExportStatus('key')).toBeNull();
});
