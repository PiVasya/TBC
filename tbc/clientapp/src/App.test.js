import { act, render, screen, fireEvent, within } from '@testing-library/react';
import App from './App';
import { listBots, startBot, stopBot, getBuildJob } from './api/botApi';
import { getContainers } from './api/containerApi';

jest.mock('./components/NodeEditor', () => () => null);
jest.mock('./api/botApi', () => ({
    listBots: jest.fn(), getBot: jest.fn(), deleteBot: jest.fn(), getBuildJob: jest.fn(),
    startBot: jest.fn(), stopBot: jest.fn()
}));
jest.mock('./api/containerApi', () => ({ getContainers: jest.fn() }));

let stream;
class MockEventSource {
    constructor(url) { this.url = url; this.listeners = {}; this.close = jest.fn(); stream = this; }
    addEventListener(name, callback) { this.listeners[name] = callback; }
    emit(name, data = {}) { this.listeners[name]?.({ data: JSON.stringify(data) }); }
}
const bot = { id: 1, name: 'Test bot', status: 'Running', containerId: 'old-container' };
const job = { id: 22, botId: 1, kind: 'Rebuild', status: 'Building' };

beforeEach(() => {
    jest.useFakeTimers();
    jest.clearAllMocks();
    global.EventSource = MockEventSource;
    getContainers.mockResolvedValue([{ id: 'old-container', status: 'running' }]);
    getBuildJob.mockResolvedValue(job);
});
afterEach(() => { jest.useRealTimers(); delete global.EventSource; });

test('loads the initial list, uses SSE, and makes no periodic HTTP requests', async () => {
    listBots.mockResolvedValue([{ ...bot, latestBuild: job }]);
    const view = render(<App />);
    expect(await screen.findByText('Running')).toBeInTheDocument();
    expect(stream.url).toBe('/api/live');
    expect(screen.getByRole('link', { name: /Панель бота/ })).toHaveAttribute('href', '/bots/1/');
    expect(screen.getByText('Пересборка #22: Сборка образа')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Stop' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Edit' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Delete' })).toBeDisabled();
    expect(screen.getByRole('button', { name: '+ Новый бот' })).toBeEnabled();
    await act(async () => stream.emit('ready'));
    expect(screen.getByText('Live · SSE')).toBeInTheDocument();
    const botCalls = listBots.mock.calls.length, dockerCalls = getContainers.mock.calls.length;
    await act(async () => { jest.advanceTimersByTime(60000); });
    expect(listBots).toHaveBeenCalledTimes(botCalls);
    expect(getContainers).toHaveBeenCalledTimes(dockerCalls);
    listBots.mockResolvedValue([{ ...bot, latestBuild: { ...job, status: 'Failed', failedStage: 'Building', error: 'Test build error' } }]);
    await act(async () => stream.emit('refresh', { scope: 'bots' }));
    expect(screen.getByText('Пересборка #22: Ошибка сборки')).toBeInTheDocument();
    expect(screen.getByText(/Test build error/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Stop' })).toBeEnabled();
    expect(getContainers).toHaveBeenCalledTimes(dockerCalls);
    view.unmount();
    expect(stream.close).toHaveBeenCalledTimes(1);
});

test('start animates only actual accepted and SSE build stages', async () => {
    listBots.mockResolvedValue([{ ...bot, status: 'Stopped', containerId: null }]);
    getContainers.mockResolvedValue([]);
    let accept;
    startBot.mockReturnValue(new Promise(resolve => { accept = resolve; }));
    render(<App />);
    const button = await screen.findByRole('button', { name: 'Build & Start' });
    await act(async () => stream.emit('ready'));
    fireEvent.click(button);
    expect(startBot).toHaveBeenCalledTimes(1);
    expect(button).toBeDisabled();
    const accepted = { id: 23, botId: 1, kind: 'Start', status: 'Queued' };
    listBots.mockResolvedValue([{ ...bot, status: 'Stopped', containerId: null, latestBuild: accepted }]);
    await act(async () => { accept(accepted); });
    expect(startBot).toHaveBeenCalledTimes(1);
    expect(screen.getByText('Запуск #23: В очереди')).toBeInTheDocument();
    const dialog = within(screen.getByRole('dialog'));
    expect(dialog.getByText('Запрос принят, схема и задание сохранены')).toBeInTheDocument();
    await act(async () => stream.emit('progress', { key: 'build:23', botId: 1, jobId: 23, kind: 'Start', completedSteps: 4, state: 'running' }));
    expect(dialog.getByText('Файлы проекта записаны')).toBeInTheDocument();
    expect(dialog.queryByText('Docker-образ успешно собран')).not.toBeInTheDocument();
    await act(async () => { jest.advanceTimersByTime(60000); });
    expect(dialog.queryByText('Docker-образ успешно собран')).not.toBeInTheDocument();
    await act(async () => stream.emit('progress', { key: 'build:23', botId: 1, jobId: 23, kind: 'Start', completedSteps: 10, state: 'succeeded' }));
    expect(dialog.getByText('Задание успешно завершено')).toBeInTheDocument();
    await act(async () => stream.emit('progress', { key: 'build:23', botId: 1, jobId: 23, kind: 'Start', completedSteps: 2, state: 'running' }));
    expect(dialog.getByText('Задание успешно завершено')).toBeInTheDocument();
});

test('stop correlates progress before HTTP completion', async () => {
    listBots.mockResolvedValue([bot]);
    let finish;
    stopBot.mockReturnValue(new Promise(resolve => { finish = resolve; }));
    render(<App />);
    const button = await screen.findByRole('button', { name: 'Stop' });
    await act(async () => stream.emit('ready'));
    fireEvent.click(button);
    expect(stopBot).toHaveBeenCalledTimes(1);
    const [, key] = stopBot.mock.calls[0];
    expect(key).toMatch(/^[a-f0-9]{32}$/);
    const dialog = within(screen.getByRole('dialog'));
    await act(async () => stream.emit('progress', { key, botId: 1, jobId: null, kind: 'Stop', completedSteps: 2, state: 'running' }));
    expect(dialog.getByText('Контейнер остановлен или отсутствовал')).toBeInTheDocument();
    expect(dialog.queryByText('Статус Stopped сохранён')).not.toBeInTheDocument();
    await act(async () => stream.emit('progress', { key, botId: 1, jobId: null, kind: 'Stop', completedSteps: 5, state: 'succeeded' }));
    expect(dialog.getByText('Статус Stopped сохранён')).toBeInTheDocument();
    listBots.mockResolvedValue([{ ...bot, containerId: null, status: 'Stopped' }]);
    getContainers.mockResolvedValue([]);
    await act(async () => finish());
});

test('Docker failure does not hide PostgreSQL build progress', async () => {
    listBots.mockResolvedValue([{ ...bot, latestBuild: job }]);
    getContainers.mockRejectedValue(new Error('Docker down'));
    render(<App />);
    expect(await screen.findByText('Пересборка #22: Сборка образа')).toBeInTheDocument();
    expect(screen.getByText(/Состояние Docker недоступно/)).toBeInTheDocument();
    expect(screen.getByText('Running (по БД)')).toBeInTheDocument();
});
