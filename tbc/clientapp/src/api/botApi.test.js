import { createBot, startBot, rebuildBot, getBuildJob } from './botApi';

const job = { id: 9, botId: 3, status: 'Queued' };
const response = (status = 202, payload = job) => ({
    ok: status >= 200 && status < 300, status, json: async () => payload
});
beforeEach(() => { global.fetch = jest.fn().mockResolvedValue(response()); });
afterEach(() => { delete global.fetch; });

test('creation and start return the accepted job', async () => {
    expect(await createBot({ name: 'bot' })).toEqual(job);
    expect(await startBot(3)).toEqual(job);
    expect(fetch).toHaveBeenLastCalledWith('/api/bots/3/start', { method: 'POST' });
});

test('rebuild posts schema and settings together', async () => {
    const data = { name: 'new', telegramToken: 'test', adminId: '1', schema: { nodes: [], edges: [] } };
    expect(await rebuildBot(3, data)).toEqual(job);
    expect(fetch).toHaveBeenCalledTimes(1);
    expect(fetch.mock.calls[0][0]).toBe('/api/bots/3/rebuild');
    expect(JSON.parse(fetch.mock.calls[0][1].body)).toEqual(data);
});

test('does not interpret an old synchronous response as acceptance', async () => {
    fetch.mockResolvedValue(response(200));
    await expect(startBot(3)).rejects.toThrow('HTTP 202');
});

test('surfaces conflicts and reads the job by bot and job ID', async () => {
    fetch.mockResolvedValueOnce(response(409, { error: 'Busy' }));
    await expect(startBot(3)).rejects.toThrow('Busy');
    fetch.mockResolvedValueOnce(response(200));
    expect(await getBuildJob(3, 9)).toEqual(job);
    expect(fetch.mock.calls[1][0]).toBe('/api/bots/3/build-jobs/9');
});
