import React, { useEffect, useRef, useState } from 'react';
import { operationActive, operationLabels, operationSummary, operationTimeline, exportTargetLabels } from '../operationProgress';
import './OperationProgress.css';
import { exportDownloadUrl } from '../api/exportApi';

export function OperationProgress({ operation, onClose, onReleaseExport }) {
    const dialog = useRef(null);
    useEffect(() => {
        const element = dialog.current;
        if (!element.open) {
            if (typeof element.showModal === 'function') element.showModal();
            else element.setAttribute('open', ''); // test/non-dialog fallback
        }
        return () => {
            if (typeof element.close === 'function' && element.open) element.close();
        };
    }, []);
    const summary = operationSummary(operation);
    const steps = operationTimeline(operation);
    const active = operationActive(operation);
    const latestStep = steps[steps.length - 1];
    useEffect(() => {
        dialog.current?.querySelector('.operation-step:last-child')?.scrollIntoView?.({ block: 'nearest' });
    }, [latestStep?.index, latestStep?.state]);
    return (
        <dialog ref={dialog} className="operation-dialog" aria-labelledby="operation-title"
            onCancel={event => { event.preventDefault(); onClose(); }}>
            <div className="operation-heading">
                <div>
                    <div className="operation-eyebrow">TBC / ОПЕРАЦИЯ</div>
                    <h2 id="operation-title">{operationLabels[operation.kind] || operation.kind}</h2>
                    <p className="operation-bot-name">{operation.name || 'Новый бот'}{operation.job && ` · #${operation.job.id}`}{operation.exportTarget && ` · ${exportTargetLabels[operation.exportTarget]}`}</p>
                </div>
                <button type="button" className="operation-close" aria-label="Закрыть ход операции" onClick={onClose}>×</button>
            </div>
            <div className={`operation-result ${summary.state}`} role="status" aria-live="polite">
                <span className="operation-result-dot" aria-hidden="true" />
                {summary.text}
            </div>
            <ol className="operation-timeline" aria-label="Этапы операции">
                {steps.map(item => (
                    <li key={`${item.index}-${item.state}`} className={`operation-step ${item.state}`}
                        style={{ '--step-delay': `${Math.min(item.index * 65, 260)}ms` }}>
                        <span className="operation-step-icon" aria-hidden="true">{item.state === 'done' ? '✓' : item.state === 'error' ? '!' : item.state === 'unknown' ? '?' : ''}</span>
                        <div className="operation-step-content">
                            <span className="operation-step-text">{item.text}</span>
                            {item.detail && <small>{item.detail}</small>}
                        </div>
                    </li>
                ))}
            </ol>
            {!operation.liveConnected && active && <p className="operation-notice" role="status">Связь SSE прервана. Переподключаемся; последнее подтверждённое состояние сохранено.</p>}
            {operation.job?.status === 'Failed' && <p className="operation-notice error" role="alert">{operation.job.error || 'Подробности в логах API.'}</p>}
            {operation.requestState === 'unknown' && summary.state !== 'success' && <p className="operation-notice error" role="alert">{operation.error || 'Ответ сервера не получен.'}</p>}
            {operation.kind === 'Export' && operation.exportStatus?.error && summary.state === 'error' && <p className="operation-notice error" role="alert">{operation.exportStatus.error}</p>}
            {operation.kind === 'Export' && summary.state === 'success' && <div className="export-result">
                <a className="operation-action" href={exportDownloadUrl(operation.id)} download>Скачать сборку</a>
                <p>{operation.exportStatus?.fileName || `tbc-bot-${operation.id}`}{operation.exportStatus?.bytes ? ` · ${(operation.exportStatus.bytes / 1048576).toFixed(1)} МиБ` : ''}</p>
                <p>Файл хранится на сервере 1 час. Сохраните его перед удалением сборки.</p>
                {operation.exportTarget === 'linux-x64' && <code>{`chmod +x tbc-bot-${operation.id}.file && ./tbc-bot-${operation.id}.file`}</code>}
                {operation.exportTarget === 'win-x64' && <p>Запустите EXE от обычного пользователя. Токен будет запрошен при первом запуске.</p>}
                {operation.exportTarget === 'rpm-x64' && <code>{`sudo dnf install ./tbc-bot-${operation.id}.rpm\ntbc-bot-${operation.id}`}</code>}
                {operation.exportTarget === 'android-arm64' && <p>Установите APK на Android 8+ ARM64, введите токен и нажмите Start bot. Приложение использует нативную панель; работа в фоне зависит от Android.</p>}
                {operation.exportTarget === 'docker-x64' && <code>{`docker load -i tbc-bot-${operation.id}.tar\ndocker run -it --name bot-${operation.id} -p 127.0.0.1:8080:8080 -v bot-${operation.id}-data:/data tbc-export-${operation.id}:1`}</code>}
                <button className="operation-detail-link" type="button" onClick={() => { if (window.confirm('Удалить скачиваемый файл с сервера TBC?')) onReleaseExport?.(operation.id); }}>Удалить файл на сервере</button>
            </div>}
            <div className="operation-footer">
                <p>{active ? 'Можно свернуть окно: операция продолжится.' : summary.state === 'success' && operation.job ? 'Запуск контейнера подтверждён. Готовность Telegram проверяется отдельно.' : 'История текущего сеанса доступна в разделе «Операции».'}</p>
                <button type="button" className="operation-action" onClick={onClose}>{active ? 'Свернуть' : 'Закрыть'}</button>
            </div>
        </dialog>
    );
}

export function OperationDock({ operations, onOpen }) {
    const [expanded, setExpanded] = useState(false);
    if (!operations.length) return null;
    const count = operations.filter(operationActive).length;
    return (
        <aside className="operation-dock" aria-label="Последние операции">
            {expanded && <div className="operation-dock-list">
                <div className="operation-dock-caption">Последние операции этого сеанса</div>
                {operations.map(op => {
                    const summary = operationSummary(op);
                    return <button key={op.id} type="button" className="operation-dock-item" onClick={() => { setExpanded(false); onOpen(op.id); }}>
                        <span><strong>{operationLabels[op.kind]}</strong><small>{op.name || 'Новый бот'}</small></span>
                        <span className={`operation-dock-state ${summary.state}`}>{summary.text}</span>
                    </button>;
                })}
            </div>}
            <button type="button" className="operation-dock-toggle" aria-expanded={expanded} onClick={() => setExpanded(value => !value)}>
                Операции {count > 0 ? `· ${count} в работе` : `· ${operations.length}`} <span aria-hidden="true">{expanded ? '▾' : '▴'}</span>
            </button>
        </aside>
    );
}
