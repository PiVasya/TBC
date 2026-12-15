import { operationTimeline, operationSummary, preferJob, preferPhase } from './operationProgress';

test('failed deployment never presents a successful launch after the failing step', () => {
    const op = { kind: 'Rebuild', job: { status: 'Failed', failedStage: 'Deploying' }, phase: { completedSteps: 7, state: 'failed' } };
    expect(operationSummary(op).state).toBe('error');
    const lines = operationTimeline(op);
    expect(lines[7].state).toBe('error');
    expect(lines.some(line => line.text === 'Docker подтвердил запуск контейнера')).toBe(false);
});

test('an interrupted request remains uncertain; a confirmed SSE result wins over a missing HTTP response', () => {
    const op = { kind: 'Stop', requestState: 'unknown', phase: { completedSteps: 2, state: 'unknown' } };
    expect(operationSummary(op).state).toBe('unknown');
    expect(operationTimeline(op).at(-1).state).toBe('unknown');
    expect(operationSummary({ ...op, phase: { completedSteps: 5, state: 'succeeded' } }).state).toBe('success');
});

test('terminal stage and progress cannot move backwards', () => {
    const completed = { id: 8, status: 'Completed' };
    const phase = { completedSteps: 10, state: 'succeeded' };
    expect(preferJob(completed, { id: 8, status: 'Queued' })).toBe(completed);
    expect(preferPhase(phase, { completedSteps: 2, state: 'running' })).toBe(phase);
});

test('export uses real build milestones and never claims a hosted container was started', () => {
    const op = { kind: 'Export', requestState: 'accepted', phase: { completedSteps: 3, state: 'running' } };
    expect(operationSummary(op).state).toBe('active');
    expect(operationTimeline(op).map(line => line.text)).toContain('Исходники подготовлены без Telegram-токена');
    expect(operationTimeline(op).some(line => line.text.includes('готов к скачиванию'))).toBe(false);
    const done = { ...op, phase: { completedSteps: 6, state: 'succeeded' } };
    expect(operationSummary(done)).toEqual({ state: 'success', text: 'Файл готов к скачиванию' });
    expect(operationSummary({ ...done, exportUnavailable: true }).state).toBe('unknown');
});
