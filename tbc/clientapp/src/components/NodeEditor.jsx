import React, { useState, useEffect, useCallback } from 'react';
import ReactFlow, { ReactFlowProvider, Background, Controls } from 'reactflow';
import 'reactflow/dist/style.css';
import './NodeEditor.css';
import useFlow, { attachCallbacks } from '../hooks/useFlow';
import { listSchemas, getSchema } from '../api/schemaApi';
import { createBot, rebuildBot } from '../api/botApi';
import { createExport, exportTargets } from '../api/exportApi';
import NodeSettingsPanel from './InlineNodeEditor';

const req = require.context('./nodes', false, /\.jsx$/);
const nodeTypes = req.keys().reduce((acc, path) => {
    const mod = req(path);
    const name = path.replace('./', '').replace('.jsx', '');
    acc[name] = mod.default;
    return acc;
}, {});

export default function NodeEditor({
    botId,
    initialName,
    initialToken,
    initialAdminId,
    onBack,
    onCreated,
    onRebuilt,
    onOperationStart,
    onOperationError,
    initialTarget = 'site',
    onExportAccepted
}) {
    const [target, setTarget] = useState(initialTarget);
    const [androidEnabled, setAndroidEnabled] = useState(false);
    useEffect(() => {
        const controller = new AbortController();
        exportTargets(controller.signal).then(result => setAndroidEnabled(result.androidEnabled === true)).catch(() => {});
        return () => controller.abort();
    }, []);
    const [name, setName] = useState(initialName);
    const [token, setToken] = useState(initialToken);
    const [adminId, setadminId] = useState(initialAdminId);
    const [versions, setVersions] = useState([]);
    const [selectedVersion, setSelectedVersion] = useState(null);
    const [dirty, setDirty] = useState(false);
    const [saving, setSaving] = useState(false);
    const [editingNode, setEditingNode] = useState(null);

    const {
        nodes,
        edges,
        onNodesChange,
        onEdgesChange,
        onConnect,
        onEdgeDoubleClick,
        onNodeDragStop,
        addNode,
        setNodes,
        setEdges
    } = useFlow();

    const enrichNode = useCallback(n => ({
        ...n,
        data: {
            ...n.data,
            onDelete: id => {
                setNodes(xs => xs.filter(x => x.id !== id));
                setEdges(es => es.filter(e => e.source !== id && e.target !== id));
            },
            onEdit: () => setEditingNode(n)
        }
    }), [setNodes, setEdges]);

    useEffect(() => {
        const changed =
            JSON.stringify({ nodes, edges }) !== JSON.stringify({ nodes: [], edges: [] });
        setDirty(
            name !== initialName ||
            token !== initialToken ||
            adminId !== initialAdminId ||
            changed
        );
    }, [name, token, adminId, nodes, edges, initialName, initialToken, initialAdminId]);

    useEffect(() => {
        if (!botId) return;
        (async () => {
            const vs = await listSchemas(botId);
            setVersions(vs);
            if (!vs.length) return;

            const latest = vs[0];
            setSelectedVersion(latest.id);

            const schema = await getSchema(botId, latest.id);
            setNodes(attachCallbacks(schema.nodes || [], setNodes, setEdges));
            setEdges(schema.edges);
        })();
    }, [botId, enrichNode, setNodes, setEdges]);

    const handleSave = async () => {
        if (saving || (target === 'site' && !dirty) || !name.trim() || !nodes.length) return;
        setSaving(true);
        const operationId = target === 'site' ? onOperationStart?.(botId ? 'Rebuild' : 'Create', name, botId)
            : onOperationStart?.('Export', name, 0, null, target);
        try {
            if (target !== 'site') {
                const result = await createExport({ name, target, adminId, schema: { nodes, edges } }, operationId);
                onExportAccepted?.(operationId, result);
                // Export does not register a hosted bot or save the editor's
                // graph to PostgreSQL. Keep the editor open for other formats.
                return;
            }
            if (!botId) {
                const job = await createBot({ name, telegramToken: token, adminId, schema: { nodes, edges } });
                onCreated(job, operationId);
            } else {
                const job = await rebuildBot(botId, {
                    name, telegramToken: token, adminId, schema: { nodes, edges }
                });
                onRebuilt(job, operationId);
            }
            setDirty(false);
        } catch (e) {
            if (operationId != null && onOperationError) onOperationError(operationId, e);
            else alert('Не удалось сохранить или пересобрать бота: ' + e.message);
        } finally {
            setSaving(false);
        }
    };

    return (
        <div className="node-editor-container">
            <div className="sidebar">
                <button className="app-button outline sm" disabled={saving} onClick={onBack}>← Назад</button>
                <h3>{botId ? 'Редактировать бота' : 'Новый бот'}</h3>

                <label>Имя бота<br />
                    <input className="form-input" value={name} onChange={e => setName(e.target.value)} />
                </label>
                <label>Тип сборки<br />
                    <select className="form-input" value={target} onChange={e => setTarget(e.target.value)} disabled={saving}>
                        <option value="site">Запустить на сайте</option>
                        <option value="linux-x64">Linux x64 · .file (ELF)</option>
                        <option value="win-x64">Windows x64 · .exe</option>
                        <option value="rpm-x64">Fedora / RPM x64 · .rpm</option>
                        <option value="android-arm64" disabled={!androidEnabled}>Android ARM64 · .apk{!androidEnabled ? ' (нужен SDK)' : ''}</option>
                        <option value="docker-x64">Docker Linux x64 · .tar</option>
                    </select>
                </label>
                {target === 'site' ? <label>Telegram-токен<br />
                    <input className="form-input" type="password" autoComplete="off" value={token} onChange={e => setToken(e.target.value)} />
                </label> : <p className="export-hint">Токен задаётся при первом запуске скачанного бота. Сборка не создаёт и не запускает бота на сайте.</p>}
                {!androidEnabled && <p className="export-hint">APK доступен после включения Android SDK на сервере.</p>}
                <label>Чат айди админа<br />
                    <input className="form-input" value={adminId} onChange={e => setadminId(e.target.value)} />
                </label>

                <button className="app-button sm" disabled={saving || !name.trim() || !nodes.length || (target === 'site' && !dirty)} onClick={handleSave}>{saving ? 'Отправка…' : target === 'site' ? (botId ? 'Сохранить и пересобрать' : 'Собрать и запустить') : 'Собрать файл'}</button>

                <h3>Версии схемы</h3>
                <div style={{ margin: '0.5rem 0' }}>
                    <select
                        className="form-input"
                        value={selectedVersion || ''}
                        onChange={async e => {
                            const vid = +e.target.value;
                            setSelectedVersion(vid);
                            const schema = await getSchema(botId, vid);
                            setNodes(attachCallbacks(schema.nodes || [], setNodes, setEdges));
                            setEdges(schema.edges);
                        }}
                    >
                        <option value="" disabled>Выберите…</option>
                        {versions.map(v =>
                            <option key={v.id} value={v.id}>
                                {new Date(v.createdAt).toLocaleString()}
                            </option>
                        )}
                    </select>
                    <button
                        className="app-button sm"
                        style={{ marginLeft: 8 }}
                        onClick={async () => {
                            if (!selectedVersion) return;
                            const schema = await getSchema(botId, selectedVersion);
                            setNodes(attachCallbacks(schema.nodes || [], setNodes, setEdges));
                            setEdges(schema.edges);
                        }}
                    >🔄 Загрузить</button>
                </div>

                <h3>Типы нод</h3>
                {Object.keys(nodeTypes).map(t =>
                    <button
                        key={t}
                        className="app-button sm"
                        onClick={() => addNode(t)}
                    >{t}</button>
                )}
            </div>

            <div className="canvas-area">
                <ReactFlowProvider>
                    <ReactFlow
                        nodes={nodes}
                        edges={edges}
                        onNodesChange={onNodesChange}
                        onEdgesChange={onEdgesChange}
                        onConnect={onConnect}
                        onEdgeDoubleClick={onEdgeDoubleClick}
                        onNodeDragStop={onNodeDragStop}
                        nodeTypes={nodeTypes}
                        fitView
                    >
                        <Background gap={16} />
                        <Controls />
                    </ReactFlow>
                </ReactFlowProvider>
            </div>

            {editingNode && (
                <NodeSettingsPanel
                    node={editingNode}
                    onClose={() => setEditingNode(null)}
                    onSave={upd => {
                        setNodes(ns => ns.map(n =>
                            n.id === editingNode.id
                                ? { ...n, data: { ...n.data, ...upd } }
                                : n
                        ));
                    }}
                />
            )}
        </div>
    );
}
