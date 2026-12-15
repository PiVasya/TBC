import { act, render, screen, fireEvent } from '@testing-library/react';
import App from './App';
import { listBots, startBot } from './api/botApi';
import { getContainers } from './api/containerApi';

jest.mock('./components/NodeEditor', () => () => null);
jest.mock('./api/botApi', () => ({
    listBots: jest.fn(), getBot: jest.fn(), deleteBot: jest.fn(),
    startBot: jest.fn(), stopBot: jest.fn()
}));
jest.mock('./api/containerApi', () => ({ getContainers: jest.fn() }));

const bot = { id: 1, name: 'Test bot', status: 'Running', containerId: 'old-container' };
const job = { id: 22, botId: 1, kind: 'Rebuild', status: 'Building' };

beforeEach(() => {
    jest.useFakeTimers();
    jest.clearAllMocks();
    getContainers.mockResolvedValue([{ id: 'old-container', status: 'running' }]);
});
afterEach(() => jest.useRealTimers());

test('shows the running bot and its new build separately, including on initial load', async () => {
    listBots.mockResolvedValue([{ ...bot, latestBuild: job }]);
    render(<App />);
    expect(await screen.findByText('Running')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: /Панель бота/ })).toHaveAttribute('href', '/bots/1/');
    expect(screen.getByText('Пересборка #22: Сборка образа')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Stop' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Edit' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Delete' })).toBeDisabled();
    expect(screen.getByRole('button', { name: '+ Новый бот' })).toBeEnabled();

    listBots.mockResolvedValue([{ ...bot, latestBuild: { ...job, status: 'Failed', failedStage: 'Building', error: 'Test build error' } }]);
    await act(async () => { jest.advanceTimersByTime(2000); });
    expect(screen.getByText('Пересборка #22: Ошибка сборки')).toBeInTheDocument();
    expect(screen.getByText(/Test build error/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Stop' })).toBeEnabled();
});

test('a start request accepts a job rather than waiting for a deployment', async () => {
    listBots.mockResolvedValue([{ ...bot, status: 'Stopped', containerId: null }]);
    getContainers.mockResolvedValue([]);
    let accept;
    startBot.mockReturnValue(new Promise(resolve => { accept = resolve; }));
    render(<App />);
    const button = await screen.findByRole('button', { name: 'Build & Start' });
    fireEvent.click(button);
    expect(button).toBeDisabled();
    const accepted = { id: 23, botId: 1, kind: 'Start', status: 'Queued' };
    listBots.mockResolvedValue([{ ...bot, status: 'Stopped', containerId: null, latestBuild: accepted }]);
    await act(async () => { accept(accepted); });
    expect(startBot).toHaveBeenCalledTimes(1);
    expect(screen.getByText('Запуск #23: В очереди')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Build & Start' })).toBeDisabled();
});

test('a Docker polling failure does not hide PostgreSQL build progress', async () => {
    listBots.mockResolvedValue([{ ...bot, latestBuild: job }]);
    getContainers.mockRejectedValue(new Error('Docker down'));
    render(<App />);
    expect(await screen.findByText('Пересборка #22: Сборка образа')).toBeInTheDocument();
    expect(screen.getByText(/Состояние Docker недоступно/)).toBeInTheDocument();
    expect(screen.getByText('Running (по БД)')).toBeInTheDocument();
});
