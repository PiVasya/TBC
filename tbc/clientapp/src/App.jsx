import React, { useState, useEffect, useRef } from 'react';
import { listBots, getBot, deleteBot, startBot, stopBot } from './api/botApi';
import NodeEditor from './components/NodeEditor';
import { getContainers } from './api/containerApi';
import './App.css';
import './BotList.css';
import './Loading.css';

const activeStages = new Set(['Queued', 'Generating', 'Building', 'Deploying']);
const stageLabels = {
    Queued: 'В очереди', Generating: 'Генерация кода', Building: 'Сборка образа',
    Deploying: 'Развёртывание', Completed: 'Сборка завершена',
    Failed: 'Ошибка сборки', Cancelled: 'Сборка отменена'
};
const kindLabels = { Create: 'Создание', Start: 'Запуск', Rebuild: 'Пересборка' };
const isActive = job => activeStages.has(job?.status);
const pollInterval = 2000;

function BuildStatus({ job }) {
    if (!job) return null;
    return (
        <div className={`build-status ${job.status === 'Failed' ? 'failed' : isActive(job) ? 'active' : ''}`} role="status">
            <span>{kindLabels[job.kind] || job.kind} #{job.id}: {stageLabels[job.status] || job.status}</span>
            {job.status === 'Failed' && (
                <small>{job.failedStage ? `${stageLabels[job.failedStage] || job.failedStage}: ` : ''}{job.error || 'Подробности в логах API.'}</small>
            )}
        </div>
    );
}

export default function App() {
    const [mode, setMode] = useState('list');
    const [bots, setBots] = useState([]);
    const [containers, setContainers] = useState([]);
    const [selected, setSelected] = useState(null);
    const [loading, setLoading] = useState(true);
    const [botError, setBotError] = useState('');
    const [containerError, setContainerError] = useState('');
    const [containersKnown, setContainersKnown] = useState(false);
    const [refresh, setRefresh] = useState(0);
    const [pendingIds, setPendingIds] = useState(new Set());
    const pending = useRef(new Set());

    const refreshData = () => setRefresh(value => value + 1);

    useEffect(() => {
        if (mode !== 'list') return undefined;
        const controller = new AbortController();
        const signal = controller.signal;
        let botTimer, containerTimer;
        // Independent, non-overlapping polls: a slow/broken Docker API must
        // not hide job progress from PostgreSQL. Reopening the list resumes both.
        async function pollBots() {
            try {
                const list = await listBots(signal);
                if (!signal.aborted) { setBots(list); setBotError(''); }
            } catch (e) {
                if (!signal.aborted) setBotError(e.message);
            } finally {
                if (!signal.aborted) {
                    setLoading(false);
                    botTimer = setTimeout(pollBots, pollInterval);
                }
            }
        }
        async function pollContainers() {
            try {
                const list = await getContainers(signal);
                if (!signal.aborted) {
                    setContainers(list); setContainersKnown(true); setContainerError('');
                }
            } catch (e) {
                if (!signal.aborted) { setContainersKnown(false); setContainerError(e.message); }
            } finally {
                if (!signal.aborted) containerTimer = setTimeout(pollContainers, pollInterval);
            }
        }
        pollBots();
        pollContainers();
        return () => {
            controller.abort();
            clearTimeout(botTimer);
            clearTimeout(containerTimer);
        };
    }, [mode, refresh]);

    async function withPending(bot, operation) {
        if (pending.current.has(bot.id) || isActive(bot.latestBuild)) return;
        pending.current.add(bot.id);
        setPendingIds(new Set(pending.current));
        try {
            await operation();
        } catch (e) {
            alert(e.message);
        } finally {
            pending.current.delete(bot.id);
            setPendingIds(new Set(pending.current));
            refreshData();
        }
    }

    // Keep an accepted job visible immediately, without waiting for the next poll.
    function rememberJob(job) {
        if (!job) return;
        setBots(list => list.map(bot => bot.id === job.botId && (!bot.latestBuild || bot.latestBuild.id < job.id)
            ? { ...bot, latestBuild: job } : bot));
    }

    function startNew() {
        setSelected(null);
        setMode('new');
    }

    const openEdit = bot => withPending(bot, async () => {
        const full = await getBot(bot.id);
        if (isActive(full.latestBuild)) throw new Error('Для бота уже выполняется сборка.');
        setSelected(full);
        setMode('edit');
    });

    const remove = bot => {
        if (!window.confirm(`Удалить "${bot.name}"?`)) return;
        return withPending(bot, async () => {
            await deleteBot(bot.id);
            setBots(list => list.filter(b => b.id !== bot.id));
        });
    };
    const handleStart = bot => withPending(bot, async () => rememberJob(await startBot(bot.id)));
    const handleStop = bot => withPending(bot, () => stopBot(bot.id));

    function onDone(job) {
        rememberJob(job);
        setMode('list');
        refreshData();
    }

    return (
        <div className="app-container">
            {mode === 'list' && (loading
                ? <div className="panel loading-panel">Загрузка…</div>
                : <div className="panel">
                    <h2>Список ботов</h2>
                    <button className="app-button sm" onClick={startNew}>+ Новый бот</button>
                    {botError && <p role="alert" className="build-status failed">Не удалось обновить список ботов: {botError}. Повторяем запрос.</p>}
                    {containerError && <p role="status">Состояние Docker недоступно: {containerError}</p>}
                    <ul className="bot-list">
                        {bots.map(b => {
                            const ctr = containersKnown ? containers.find(c => c.id === b.containerId) : null;
                            const running = ctr?.status === 'running';
                            const busy = pendingIds.has(b.id) || isActive(b.latestBuild);
                            const cls = `bot-row ${ctr ? (running ? 'running' : 'stopped') : isActive(b.latestBuild) ? 'pending' : 'missing'}`;
                            const runtimeStatus = ctr ? (running ? 'Running' : 'Stopped') :
                                !containersKnown ? `${b.status} (по БД)` :
                                    b.containerId ? 'Контейнер не найден' : b.status;
                            return (
                                <li key={b.id} className={cls}>
                                    <div className="bot-info">
                                        <strong>{b.name}</strong>
                                        <span className="bot-status">{runtimeStatus}</span>
                                        <BuildStatus job={b.latestBuild} />
                                    </div>
                                    <div className="button-group">
                                        {(!ctr || !running) && (
                                            <button className="app-button sm" disabled={busy || (!containersKnown && !!b.containerId)} onClick={() => handleStart(b)}>
                                                {ctr ? 'Start' : 'Build & Start'}
                                            </button>
                                        )}
                                        {running && (
                                            <button className="app-button outline sm" disabled={busy} onClick={() => handleStop(b)}>Stop</button>
                                        )}
                                        {running && <a className="bot-dashboard-link" href={`/bots/${b.id}/`} target="_blank" rel="noopener noreferrer">Панель бота ↗</a>}
                                        <button className="app-button sm" disabled={busy} onClick={() => openEdit(b)}>Edit</button>
                                        <button className="app-button outline sm" disabled={busy} onClick={() => remove(b)}>Delete</button>
                                    </div>
                                </li>
                            );
                        })}
                    </ul>
                </div>)}
            {(mode === 'new' || (mode === 'edit' && selected)) && (
                <div style={{ flex: 1 }}>
                    <NodeEditor
                        botId={mode === 'edit' ? selected.id : null}
                        initialName={mode === 'edit' ? selected.name : ''}
                        initialToken={mode === 'edit' ? selected.telegramToken : ''}
                        initialAdminId={mode === 'edit' ? selected.adminId : ''}
                        onBack={() => setMode('list')}
                        onCreated={onDone}
                        onRebuilt={onDone}
                    />
                </div>
            )}
        </div>
    );
}
