// Persisted job stages and fine-grained SSE milestones are both authoritative.
export const activeStages = ['Queued', 'Generating', 'Building', 'Deploying'];
export const isActive = job => activeStages.includes(job?.status);
const terminal = ['Completed', 'Failed', 'Cancelled'];
export const operationLabels = {
    Create: 'Создание бота', Start: 'Запуск бота', Rebuild: 'Пересборка бота',
    Stop: 'Остановка бота', Delete: 'Удаление бота', Export: 'Сборка файла'
};

export function preferJob(current, incoming) {
    if (!incoming) return current;
    if (!current || incoming.id > current.id) return incoming;
    if (incoming.id < current.id || terminal.includes(current.status)) return current;
    if (terminal.includes(incoming.status)) return incoming;
    return activeStages.indexOf(incoming.status) >= activeStages.indexOf(current.status) ? incoming : current;
}

export function preferPhase(current, incoming) {
    if (!incoming) return current;
    if (!current) return incoming;
    if (current.state !== 'running' || incoming.completedSteps < current.completedSteps) return current;
    return incoming;
}

const direct = kind => kind === 'Stop' || kind === 'Delete';
const phaseOf = op => op.phase || op.exportPhase || op.exportStatus;
const succeeded = op => !op.exportUnavailable && (op.job?.status === 'Completed' || op.requestState === 'succeeded' || phaseOf(op)?.state === 'succeeded');
const failed = op => ['Failed', 'Cancelled'].includes(op.job?.status) || phaseOf(op)?.state === 'failed';
const uncertain = op => op.exportUnavailable || phaseOf(op)?.state === 'unknown' || (op.requestState === 'unknown' && !op.job && phaseOf(op)?.state !== 'running');
export const operationActive = op => !succeeded(op) && !failed(op) && !uncertain(op) &&
    (op.requestState === 'sending' || (op.kind === 'Export' && op.requestState === 'accepted') || isActive(op.job) || phaseOf(op)?.state === 'running');

const step = (waiting, done, detail) => ({ waiting, done, detail });
function buildSteps(kind) {
    return [
        step('Передаём запрос в TBC', 'Запрос принят, схема и задание сохранены'),
        step('Ожидаем исполнителя очереди', 'Задание взято в работу'),
        step('Генерируем код и подставляем секреты', 'Код и секреты подготовлены', 'Значения секретов не отображаются.'),
        step('Записываем исходники и настройки проекта', 'Файлы проекта записаны'),
        step('Собираем Docker-образ', 'Docker-образ успешно собран'),
        step('Создаём контейнер и подключаем SQLite', 'Контейнер создан, том подключён'),
        kind === 'Rebuild' ? step('Переключаем со старой версии', 'Предыдущий контейнер остановлен, если требовалось') :
            step('Проверяем предыдущий контейнер', 'Предыдущий контейнер подготовлен к переключению, если был'),
        step('Запускаем контейнер', 'Docker подтвердил запуск контейнера'),
        step('Записываем регистрацию в TBC', 'Регистрация сохранена'),
        step('Завершаем операцию', 'Задание успешно завершено')
    ];
}
function directSteps(kind) {
    const stop = kind === 'Stop';
    return [
        step('Проверяем регистрацию и доступность операции', 'Запись бота найдена, операция принята'),
        step('Останавливаем контейнер', 'Контейнер остановлен или отсутствовал'),
        step('Удаляем контейнер', 'Зарегистрированный контейнер удалён или отсутствовал'),
        step(stop ? 'Сохраняем статус Stopped' : 'Удаляем регистрацию бота', stop ? 'Статус Stopped сохранён' : 'Запись бота удалена из TBC'),
        step('Завершаем обслуживание ресурсов', 'Операция завершена, SQLite-том не удалялся')
    ];
}
export const exportTargetLabels = {
    'linux-x64': 'Linux x64 (.file)', 'win-x64': 'Windows x64 (.exe)',
    'rpm-x64': 'Fedora / RPM x64', 'android-arm64': 'Android ARM64 (.apk)', 'docker-x64': 'Docker Linux x64 (.tar)'
};
function exportSteps() {
    return [
        step('Передаём схему без токена', 'Заявка на экспорт принята'),
        step('Ожидаем исполнителя сборки', 'Сборщик взял задание'),
        step('Генерируем автономный проект', 'Исходники подготовлены без Telegram-токена'),
        step('Подготавливаем целевую сборку', 'Проект передан целевому сборщику'),
        step('Компилируем и упаковываем', 'Сборка платформы завершена'),
        step('Проверяем и сохраняем файл', 'Файл проверен и готов к скачиванию')
    ];
}
const definitionsFor = kind => kind === 'Export' ? exportSteps() : direct(kind) ? directSteps(kind) : buildSteps(kind);
const stageSteps = { Queued: 1, Generating: 2, Building: 3, Deploying: 5, Completed: 10 };

function confirmedSteps(op) {
    const definitions = definitionsFor(op.kind);
    if (succeeded(op)) return definitions.length;
    const persisted = stageSteps[op.job?.status] ?? stageSteps[op.job?.failedStage] ?? (op.job ? 1 : 0);
    return Math.max(persisted, Math.min(phaseOf(op)?.completedSteps ?? 0, definitions.length));
}

export function operationSummary(op) {
    if (succeeded(op)) return { state: 'success', text: op.kind === 'Export' ? 'Файл готов к скачиванию' : op.kind === 'Stop' ? 'Бот остановлен' : op.kind === 'Delete' ? 'Бот удалён' : 'Контейнер запущен' };
    if (op.exportUnavailable) return { state: 'unknown', text: 'Файл недоступен или срок хранения истёк' };
    if (failed(op)) return { state: 'error', text: op.job?.status === 'Cancelled' ? 'Задание отменено' : 'Операция не завершена' };
    if (uncertain(op)) return { state: 'unknown', text: 'Результат не подтверждён' };
    const steps = definitionsFor(op.kind);
    return { state: 'active', text: steps[confirmedSteps(op)]?.waiting || 'Ожидаем подтверждение сервера' };
}

// Show the current real milestone and confirmed previous milestones, never a
// timer-estimated percentage or simulated successful Docker call.
export function operationTimeline(op) {
    const definitions = definitionsFor(op.kind);
    const completed = confirmedSteps(op);
    const rows = definitions.slice(0, Math.min(completed + 1, definitions.length)).map((item, index) => {
        if (index < completed) return { index, state: 'done', text: item.done };
        if (failed(op)) return { index, state: 'error', text: op.job?.status === 'Cancelled' ? 'Задание отменено' : 'Этап не завершён', detail: item.waiting };
        if (uncertain(op)) return { index, state: 'unknown', text: 'Не удалось подтвердить результат', detail: op.kind === 'Export' ? 'Создайте новую сборку, если файл недоступен.' : 'Проверьте состояние бота перед повторным запросом.' };
        return { index, state: 'active', text: item.waiting, detail: item.detail };
    });
    // A lost response after the last known milestone is still not success.
    if (completed === definitions.length && !succeeded(op)) rows.push({ index: completed, state: uncertain(op) ? 'unknown' : failed(op) ? 'error' : 'active', text: 'Ожидаем итоговое подтверждение' });
    return rows;
}
