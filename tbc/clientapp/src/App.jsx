import React, { useState, useEffect, useRef, useCallback } from 'react';
import { listBots, getBot, getBuildJob, deleteBot, startBot, stopBot } from './api/botApi';
import NodeEditor from './components/NodeEditor';
import { getContainers } from './api/containerApi';
import { getExportStatus, releaseExport } from './api/exportApi';
import './App.css';
import './BotList.css';
import './Loading.css';
import { OperationProgress, OperationDock } from './components/OperationProgress';
import { isActive, operationActive, preferJob, preferPhase } from './operationProgress';

const stageLabels = {
    Queued: 'В очереди', Generating: 'Генерация кода', Building: 'Сборка образа',
    Deploying: 'Развёртывание', Completed: 'Сборка завершена',
    Failed: 'Ошибка сборки', Cancelled: 'Сборка отменена'
};
const kindLabels = { Create: 'Создание', Start: 'Запуск', Rebuild: 'Пересборка' };
function operationId() {
    // getRandomValues is available even when TBC is served via local HTTP.
    return Array.from(window.crypto.getRandomValues(new Uint8Array(16)), n => n.toString(16).padStart(2, '0')).join('');
}

function BuildStatus({ job, onOpen }) {
    if (!job) return null;
    return (
        <div className={`build-status ${job.status === 'Failed' ? 'failed' : isActive(job) ? 'active' : ''}`} role="status">
            <span>{kindLabels[job.kind] || job.kind} #{job.id}: {stageLabels[job.status] || job.status}</span>
            <button type="button" className="operation-detail-link" onClick={onOpen}>Ход операции</button>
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
    const [editorTarget, setEditorTarget] = useState('site');
    const [loading, setLoading] = useState(true);
    const [botError, setBotError] = useState('');
    const [containerError, setContainerError] = useState('');
    const [containersKnown, setContainersKnown] = useState(false);
    const [liveConnected, setLiveConnected] = useState(false);
    const [phases, setPhases] = useState({});
    const refreshRef = useRef(() => {});
    const [pendingIds, setPendingIds] = useState(new Set());
    const pending = useRef(new Set());
    const [operations, setOperations] = useState([]);
    const [focusedOperation, setFocusedOperation] = useState(null);
    const operationsRef = useRef(operations);
    operationsRef.current = operations;

    // Keep confirmed jobs visible even if a list request started before the
    // acceptance response. The newest persisted job always wins.
    function effectiveJob(bot) {
        return operations.reduce((latest, op) => op.job?.botId === bot.id
            ? preferJob(latest, op.job) : latest, bot.latestBuild);
    }

    function addOperation(kind, name, botId, job = null, exportTarget = null) {
        const id = operationId();
        setOperations(list => {
            // Bound finished session history, but retain all ongoing operations.
            let finished = 0;
            return [{ id, kind, name, botId, job, exportTarget, requestState: job ? 'accepted' : 'sending' },
                ...list.filter(op => operationActive(op) || ++finished <= 9)];
        });
        setFocusedOperation(id);
        return id;
    }

    const updateOperation = useCallback((id, patch) => {
        setOperations(list => list.map(op => op.id === id ? { ...op, ...patch } : op));
    }, []);

    const updateJob = useCallback((id, job) => {
        setOperations(list => list.map(op => op.id === id
            ? { ...op, job: preferJob(op.job, job) } : op));
    }, []);

    function acceptOperation(id, job) {
        if (id != null) updateOperation(id, { job, botId: job.botId, requestState: 'accepted' });
        rememberJob(job);
    }

    function acceptExport(id, status) {
        if (status?.id !== id) { failOperation(id, new Error('Некорректный ответ экспорта.')); return; }
        updateOperation(id, { requestState: 'accepted', exportStatus: status, exportUnavailable: false });
    }

    async function removeExport(id) {
        try { await releaseExport(id); updateOperation(id, { exportUnavailable: true }); }
        catch (error) { alert(error.message); }
    }

    function failOperation(id, error) {
        // A missing/failed HTTP response is not proof that no side effects
        // occurred. Do not retry mutations automatically or claim success.
        updateOperation(id, { requestState: 'unknown', error: error?.message || 'Ответ сервера не получен.' });
    }

    function openBuild(bot, job) {
        const existing = operations.find(op => op.job?.id === job.id && op.job.botId === bot.id);
        if (existing) {
            updateJob(existing.id, job);
            setFocusedOperation(existing.id);
        } else {
            addOperation(job.kind, bot.name, bot.id, job);
        }
    }

    const refreshData = () => refreshRef.current();

    useEffect(() => {
        const controller = new AbortController();
        const signal = controller.signal;
        // Every stream invalidation schedules at most one follow-up read.
        // Slow Docker responses cannot hide PostgreSQL job updates.
        function coalesced(load, success, failure, finished = () => {}) {
            let running = false, dirty = false;
            return function refresh() {
                if (signal.aborted) return;
                if (running) { dirty = true; return; }
                running = true;
                (async () => {
                    do {
                        dirty = false;
                        try {
                            const data = await load(signal);
                            if (!signal.aborted) success(data);
                        } catch (e) {
                            if (!signal.aborted) failure(e);
                        } finally {
                            if (!signal.aborted) finished();
                        }
                    } while (dirty && !signal.aborted);
                    running = false;
                })();
            };
        }
        const loadBots = coalesced(listBots, list => {
            setBots(previous => list.map(bot => {
                const old = previous.find(b => b.id === bot.id);
                return { ...bot, latestBuild: preferJob(old?.latestBuild, bot.latestBuild) };
            }));
            setBotError('');
            setOperations(ops => ops.map(op => {
                if (!op.job) return op;
                const latest = list.find(bot => bot.id === op.job.botId)?.latestBuild;
                return latest?.id === op.job.id ? { ...op, job: preferJob(op.job, latest) } : op;
            }));
        }, e => setBotError(e.message), () => setLoading(false));
        const loadContainers = coalesced(getContainers, list => {
            setContainers(list); setContainersKnown(true); setContainerError('');
        }, e => { setContainersKnown(false); setContainerError(e.message); });
        const loadAll = () => { loadBots(); loadContainers(); };
        refreshRef.current = loadAll;
        // Initial snapshot works even before the stream is connected. After that
        // only real server invalidations, reconnects and user actions read data.
        loadAll();
        let source, reconnect;
        function onReady() {
            setLiveConnected(true);
            loadAll();
            // A job can finish while disconnected and be superseded by a newer
            // job before reconnect. Resolve that particular ID once, not on a timer.
            for (const op of operationsRef.current) {
                if (op.kind === 'Export') {
                    if (!op.exportUnavailable && op.requestState !== 'sending') getExportStatus(op.id, signal).then(status => {
                        if (!signal.aborted) updateOperation(op.id, status ? { exportStatus: status, requestState: 'accepted' } : { exportUnavailable: true });
                    }).catch(() => {});
                    continue;
                }
                if (!isActive(op.job)) continue;
                getBuildJob(op.job.botId, op.job.id, signal).then(job => {
                    if (!signal.aborted && job?.id === op.job.id && job.botId === op.job.botId) updateJob(op.id, job);
                }).catch(() => { /* list and live milestones still remain available */ });
            }
        }
        function onRefresh(event) {
            let scope;
            try { scope = JSON.parse(event.data).scope; } catch { return; }
            if (scope === 'all' || scope === 'bots') loadBots();
            if (scope === 'all' || scope === 'containers') loadContainers();
        }
        function onProgress(event) {
            let phase;
            try { phase = JSON.parse(event.data); } catch { return; }
            if (!phase || typeof phase.key !== 'string' || !Number.isInteger(phase.completedSteps)) return;
            if (phase.kind === 'Export' && phase.key.startsWith('export:')) {
                const id = phase.key.slice(7);
                setOperations(ops => ops.map(op => op.id === id && op.kind === 'Export'
                    ? { ...op, exportPhase: preferPhase(op.exportPhase, phase) } : op));
                if (phase.state !== 'running' && operationsRef.current.some(op => op.kind === 'Export' && op.id === id))
                    getExportStatus(id, signal).then(status => {
                        if (!signal.aborted) updateOperation(id, status ? { exportStatus: status } : { exportUnavailable: true });
                    }).catch(() => {});
            }
            setPhases(previous => {
                const accepted = preferPhase(previous[phase.key], phase);
                if (accepted === previous[phase.key]) return previous;
                const entries = Object.entries(previous).filter(([key]) => key !== phase.key);
                return Object.fromEntries([...entries.slice(-255), [phase.key, accepted]]);
            });
        }
        function connect() {
            if (signal.aborted) return;
            source = new EventSource('/api/live');
            source.addEventListener('ready', onReady);
            source.addEventListener('refresh', onRefresh);
            source.addEventListener('progress', onProgress);
            source.onerror = () => {
                setLiveConnected(false);
                // Native EventSource reconnects on transport failure. A fatal
                // HTTP response (e.g. Nginx 502 during redeploy) closes it;
                // reconnect only that stream, never poll application data.
                if (source.readyState === 2) {
                    source.close();
                    clearTimeout(reconnect);
                    reconnect = setTimeout(connect, 2000);
                }
            };
        }
        connect();
        return () => { controller.abort(); clearTimeout(reconnect); source?.close(); refreshRef.current = () => {}; };
    }, [updateJob, updateOperation]);

    async function withPending(bot, operation) {
        if (pending.current.has(bot.id) || isActive(effectiveJob(bot))) return;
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

    // Keep an accepted job visible immediately, before the next SSE invalidation.
    function rememberJob(job) {
        if (!job) return;
        setBots(list => list.map(bot => bot.id === job.botId && (!bot.latestBuild || bot.latestBuild.id < job.id)
            ? { ...bot, latestBuild: job } : bot));
    }

    function startNew() {
        setSelected(null);
        setEditorTarget('site');
        setMode('new');
    }

    const openEdit = (bot, target = 'site') => withPending(bot, async () => {
        const full = await getBot(bot.id);
        if (isActive(full.latestBuild)) throw new Error('Для бота уже выполняется сборка.');
        setSelected(full);
        setEditorTarget(target);
        setMode('edit');
    });

    const runOperation = (bot, kind, request) => withPending(bot, async () => {
        const id = addOperation(kind, bot.name, bot.id);
        try {
            const job = await request(bot.id, id);
            if (kind === 'Start') {
                acceptOperation(id, job);
            } else {
                updateOperation(id, { requestState: 'succeeded' });
                if (kind === 'Delete') setBots(list => list.filter(b => b.id !== bot.id));
            }
        } catch (e) {
            failOperation(id, e);
        }
    });

    const remove = bot => {
        if (!window.confirm(`Удалить "${bot.name}"?`)) return;
        return runOperation(bot, 'Delete', deleteBot);
    };
    const handleStart = bot => runOperation(bot, 'Start', startBot);
    const handleStop = bot => runOperation(bot, 'Stop', stopBot);

    function onDone(job, operationId) {
        acceptOperation(operationId, job);
        setMode('list');
        refreshData();
    }

    const visibleOperations = operations.map(op => {
        const status = op.exportStatus;
        const fromStatus = status ? { key: `export:${op.id}`, botId: 0, kind: 'Export', completedSteps: status.completedSteps, state: status.state } : undefined;
        const phase = op.kind === 'Export' ? preferPhase(preferPhase(fromStatus, op.exportPhase), phases[`export:${op.id}`])
            : phases[op.job ? `build:${op.job.id}` : op.id];
        return { ...op, phase: phase?.kind === op.kind && phase.botId === op.botId ? phase : undefined, liveConnected };
    });
    const focused = visibleOperations.find(op => op.id === focusedOperation);

    return (
        <div className="app-container">
            {mode === 'list' && (loading
                ? <div className="panel loading-panel">Загрузка…</div>
                : <div className="panel">
                    <h2>Список ботов</h2>
                    <button className="app-button sm" onClick={startNew}>+ Новый бот</button>
                    <span className={`live-connection ${liveConnected ? 'online' : ''}`} role="status">{liveConnected ? 'Live · SSE' : 'Переподключение SSE…'}</span>
                    <button className="app-button outline sm" type="button" onClick={refreshData}>Обновить</button>
                    {botError && <p role="alert" className="build-status failed">Не удалось обновить список ботов: {botError}.</p>}
                    {containerError && <p role="status">Состояние Docker недоступно: {containerError}</p>}
                    <ul className="bot-list">
                        {bots.map(b => {
                            const ctr = containersKnown ? containers.find(c => c.id === b.containerId) : null;
                            const running = ctr?.status === 'running';
                            const latestBuild = effectiveJob(b);
                            const busy = pendingIds.has(b.id) || isActive(latestBuild);
                            const cls = `bot-row ${ctr ? (running ? 'running' : 'stopped') : isActive(latestBuild) ? 'pending' : 'missing'}`;
                            const runtimeStatus = ctr ? (running ? 'Running' : 'Stopped') :
                                !containersKnown ? `${b.status} (по БД)` :
                                    b.containerId ? 'Контейнер не найден' : b.status;
                            return (
                                <li key={b.id} className={cls}>
                                    <div className="bot-info">
                                        <strong>{b.name}</strong>
                                        <span className="bot-status">{runtimeStatus}</span>
                                        <BuildStatus job={latestBuild} onOpen={() => openBuild(b, latestBuild)} />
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
                                        <button className="app-button outline sm" disabled={busy} onClick={() => openEdit(b, 'linux-x64')}>Экспорт</button>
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
                        onOperationStart={addOperation}
                        onOperationError={failOperation}
                        initialTarget={editorTarget}
                        onExportAccepted={acceptExport}
                    />
                </div>
            )}
            <OperationDock operations={visibleOperations} onOpen={setFocusedOperation} />
            {focused && <OperationProgress key={focused.id} operation={focused} onReleaseExport={removeExport} onClose={() => setFocusedOperation(null)} />}
        </div>
    );
}
