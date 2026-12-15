'use strict';
(() => {
    const $ = id => document.getElementById(id);
    const fmt = new Intl.NumberFormat('ru-RU');
    const count = value => fmt.format(Number(value ?? 0));
    const time = value => {
        if (!value) return '—';
        const raw = String(value).replace(' ', 'T');
        const utc = /(?:Z|[+-]\d\d:\d\d)$/i.test(raw) ? raw : `${raw}Z`;
        const parsed = new Date(utc);
        return Number.isNaN(parsed.getTime()) ? String(value) : parsed.toLocaleString('ru-RU');
    };
    const bytes = value => {
        let n = Number(value ?? 0), i = 0;
        const units = ['Б', 'КиБ', 'МиБ', 'ГиБ', 'ТиБ'];
        while (n >= 1024 && i < units.length - 1) { n /= 1024; i++; }
        return `${n.toLocaleString('ru-RU', { maximumFractionDigits: 1 })} ${units[i]}`;
    };
    function el(tag, text, cls) {
        const node = document.createElement(tag);
        if (text !== undefined) node.textContent = text;
        if (cls) node.className = cls;
        return node;
    }
    function set(id, text) { $(id).textContent = text; }
    function showError(text) { set('error', text || ''); $('error').hidden = !text; }
    async function api(path, params, signal, method = 'GET') {
        // Relative URLs intentionally preserve /bots/{id}/ across refreshes.
        const query = params ? `?${new URLSearchParams(params)}` : '';
        const response = await fetch(`api/${path}${query}`, {
            method, signal, cache: 'no-store', credentials: 'same-origin',
            headers: method === 'POST' ? { 'X-TBC-Operation': 'checkpoint' } : {}
        });
        if (!response.ok) {
            let message;
            try { message = (await response.json()).error; } catch { /* generic fallback */ }
            throw new Error(message || `Панель временно недоступна (HTTP ${response.status}).`);
        }
        return response.json();
    }
    const state = { tab: 'overview', hours: 24, cursors: [0], nextBefore: null, userOffset: 0, table: 'Events', dbOffset: 0,
        eventFilter: { kind: '', outcome: '', search: '' }, userSearch: '', tables: [], userMore: false, dbMore: false };
    const titles = {
        overview: ['Обзор', 'Обзор активности', 'Показатели взаимодействия с вашим ботом.'],
        events: ['Журнал событий', 'Журнал событий', 'Входящие обновления, операции Telegram и исполнение сценариев.'],
        users: ['Пользователи', 'Пользователи', 'Профили Telegram, известные этому боту.'],
        database: ['База данных', 'Управление базой данных', 'Локальная SQLite, обслуживание и резервное копирование.']
    };
    const statuses = { Observed: 'Зафиксировано', Succeeded: 'Успешно', Started: 'Начато', Failed: 'Ошибка', Cancelled: 'Отменено' };
    let controller, requestGeneration = 0, refreshing = false, dirty = false;
    let streamReady = false;
    let detailController;

    function setConnection(ok) {
        $('connection-dot').className = `dot ${ok ? 'online' : 'offline'}`;
        set('connection-state', ok ? 'Данные доступны' : 'Нет связи');
    }
    function setPeriod(hours) {
        state.hours = hours;
        $('custom-hours').value = String(hours);
        document.querySelectorAll('[data-hours]').forEach(button => button.setAttribute('aria-pressed', String(Number(button.dataset.hours) === hours)));
        state.cursors = [0]; state.nextBefore = null;
        refresh();
    }
    function switchTab(tab) {
        if (!titles[tab]) return;
        state.tab = tab;
        for (const key of Object.keys(titles)) $(key).hidden = key !== tab;
        document.querySelectorAll('[data-tab]').forEach(button => {
            if (button.dataset.tab === tab) button.setAttribute('aria-current', 'page');
            else button.removeAttribute('aria-current');
        });
        $('period-panel').hidden = !['overview', 'events'].includes(tab);
        set('breadcrumb', `ПАНЕЛЬ БОТА / ${titles[tab][0].toUpperCase()}`);
        set('page-title', titles[tab][1]); set('page-description', titles[tab][2]);
        refresh();
    }
    function table(id, columns, rows, render = row => columns.map(c => row[c[0]] ?? '—')) {
        const head = $(id).tHead, body = $(id).tBodies[0];
        const header = el('tr');
        for (const [, title] of columns) { const cell = el('th', title); cell.scope = 'col'; header.append(cell); }
        head.replaceChildren(header);
        body.replaceChildren();
        if (!rows.length) {
            const tr = el('tr'), td = el('td', 'Нет записей', 'empty'); td.colSpan = columns.length; tr.append(td); body.append(tr); return;
        }
        for (const row of rows) {
            const tr = el('tr');
            for (const item of render(row)) {
                const td = el('td');
                if (item instanceof Node) td.append(item); else td.textContent = String(item ?? '—');
                tr.append(td);
            }
            body.append(tr);
        }
    }
    function outcome(value) {
        const cls = Object.hasOwn(statuses, value) ? value : '';
        return el('span', statuses[value] ?? value ?? '—', `state ${cls}`);
    }
    function eventLink(row) {
        const button = el('button', row.kind, 'detail-link');
        button.type = 'button'; button.addEventListener('click', () => openEvent(row.id)); return button;
    }
    const recentColumns = [['atUtc','Время'], ['kind','Событие'], ['outcome','Результат'], ['userId','Пользователь'], ['content','Содержание']];
    function renderRecent(rows) {
        table('recent-table', recentColumns, rows, row => [time(row.atUtc), eventLink(row), outcome(row.outcome), row.userId, row.errorMessage || row.content || '—']);
    }
    const svgNS = 'http://www.w3.org/2000/svg';
    function svg(tag, attrs, text) {
        const node = document.createElementNS(svgNS, tag);
        for (const [k,v] of Object.entries(attrs)) node.setAttribute(k, String(v));
        if (text !== undefined) node.textContent = text;
        return node;
    }
    function renderChart(series) {
        const W = 780, H = 200, x0 = 44, y0 = 181, chartH = 164, chartW = W - x0 - 8;
        const max = Math.max(1, ...series.map(s => Number(s.incoming) + Number(s.outgoing)));
        const scale = Math.max(4, Math.ceil(max / 4) * 4);
        const graph = svg('svg', { viewBox: `0 0 ${W} ${H}`, preserveAspectRatio: 'none', 'aria-hidden': 'true' });
        for (let i=0;i<=4;i++) {
            const y = y0 - chartH*i/4;
            graph.append(svg('line', { x1:x0, x2:W-8, y1:y, y2:y, stroke:'#e2e8f0', 'stroke-width':1 }));
            graph.append(svg('text', { x:x0-6, y:y+4, fill:'#64748b', 'font-size':11, 'text-anchor':'end' }, count(scale*i/4)));
        }
        const width = chartW / Math.max(1, series.length), barWidth = Math.max(2, width*.73);
        series.forEach((s,i) => {
            const inH = Number(s.incoming)/scale*chartH, outH = Number(s.outgoing)/scale*chartH;
            const x = x0+i*width+(width-barWidth)/2;
            const group = svg('g', {});
            group.append(svg('title', {}, `${time(s.startUtc)} — ${time(s.endUtc)}\nВходящие: ${count(s.incoming)}\nИсходящие: ${count(s.outgoing)}`));
            group.append(svg('rect', { x, y:y0-inH, width:barWidth, height:inH, fill:'#2563eb', rx:1.5 }));
            group.append(svg('rect', { x, y:y0-inH-outH, width:barWidth, height:outH, fill:'#14b8a6', rx:1.5 }));
            // Make even an empty interval hoverable.
            group.append(svg('rect', { x:x0+i*width, y:0, width, height:y0, fill:'transparent' }));
            graph.append(group);
        });
        $('chart').replaceChildren(graph);
        $('chart').setAttribute('aria-label', `Динамика сообщений: ${count(series.reduce((a,s)=>a+Number(s.incoming),0))} входящих, ${count(series.reduce((a,s)=>a+Number(s.outgoing),0))} исходящих.`);
        $('chart-labels').replaceChildren(...(series.length ? [el('span',time(series[0].startUtc)),el('span',time(series[Math.floor(series.length/2)].startUtc)),el('span',time(series.at(-1).endUtc))] : []));
    }
    function renderActivity(rows) {
        const max = Math.max(1, ...rows.map(r => Number(r.count)));
        const container = $('activity'); container.replaceChildren();
        for (const row of rows) {
            const item = el('div', undefined, 'activity-row');
            const bar = el('progress'); bar.max = max; bar.value = Number(row.count); bar.setAttribute('aria-label', `${row.kind}: ${count(row.count)}`);
            item.append(el('span',row.kind),el('strong',count(row.count)),bar); container.append(item);
        }
        if (!rows.length) container.append(el('div','Нет активности за период','empty-text'));
    }
    function renderOverview(data) {
        for (const name of ['messages','uniqueUsers','incoming','outgoing','newUsers','activeChats','buttons','answers','failures','events']) set(`m-${name}`, count(data.totals[name]));
        set('m-totalUsers', `За всё время: ${count(data.totals.totalUsers)}`);
        set('period-range', `${time(data.startUtc)} — ${time(data.endUtc)}`);
        set('chart-caption', `${data.series.length} интервалов · ${count(data.bucketSeconds/60)} мин. на интервал`);
        renderChart(data.series); renderActivity(data.activity); renderRecent(data.recent);
    }
    function renderEvents(data) {
        set('period-range', `${time(data.startUtc)} — ${time(data.endUtc)}`);
        state.nextBefore = data.nextBefore;
        table('events-table', [...recentColumns.slice(0,3),['chatId','Чат'],['userId','Пользователь'],['schemaId','Схема'],['content','Содержание']], data.rows,
            row => [time(row.atUtc), eventLink(row), outcome(row.outcome), row.chatId, row.userId, row.schemaId, row.errorMessage || row.content || '—']);
        set('events-page', `Страница ${state.cursors.length}`);
        $('events-prev').disabled = state.cursors.length === 1; $('events-next').disabled = data.nextBefore == null;
    }
    function renderUsers(data) {
        state.userMore = data.hasMore;
        table('users-table', [['id','Telegram ID'],['username','Username'],['name','Имя'],['firstSeenUtc','Первое появление'],['lastSeenUtc','Последняя активность']], data.rows,
            row => [row.id, row.username ? `@${row.username}` : '—', [row.firstName,row.lastName].filter(Boolean).join(' ') || '—', time(row.firstSeenUtc), time(row.lastSeenUtc)]);
        set('users-page', `Страница ${state.userOffset/50+1}`);
        $('users-prev').disabled = state.userOffset === 0; $('users-next').disabled = !state.userMore;
    }
    function renderDatabase(data, page) {
        state.tables = data.tables;
        set('db-size', bytes(data.databaseBytes)); set('db-version', `SQLite ${data.sqliteVersion}`);
        set('db-wal', bytes(data.walBytes)); set('db-shm', `SHM: ${bytes(data.shmBytes)}`);
        set('db-mode', String(data.journalMode).toUpperCase()); set('db-pages', `${count(data.pageCount)} страниц · ${count(data.freePages)} свободных`);
        $('migrations').replaceChildren(...data.migrations.map(m => { const div=el('div'); div.append(el('strong',m.id),el('small',`EF Core ${m.version}`)); return div; }));
        $('table-list').replaceChildren(...data.tables.map(t => {
            const button=el('button',t.name); button.type='button'; button.setAttribute('aria-pressed', String(state.table===t.name));
            button.append(el('small',`${count(t.rows)} записей`)); button.addEventListener('click',()=>{ state.table=t.name; state.dbOffset=0; refresh(); }); return button;
        }));
        set('selected-table',page.table); set('table-total',`${count(data.tables.find(t=>t.name===page.table)?.rows)} записей`);
        const columns = Object.keys(page.rows[0] || {}).map(key => [key,key]);
        table('db-table', columns.length ? columns : [['empty','Записи']], page.rows);
        state.dbMore=page.hasMore;
        set('db-page',`Страница ${state.dbOffset/50+1}`); $('db-prev').disabled=state.dbOffset===0; $('db-next').disabled=!page.hasMore;
    }
    async function openEvent(id) {
        detailController?.abort(); detailController = new AbortController(); const signal=detailController.signal;
        const dialog=$('event-detail'); $('detail-body').replaceChildren(el('p','Загрузка…')); if (!dialog.open) dialog.showModal();
        try {
            const data=await api('event',{id},signal);
            if(signal.aborted) return;
            const list=el('dl');
            for(const [key,value] of Object.entries(data)) { list.append(el('dt',key),el('dd',key==='AtUtc'?time(value):String(value ?? '—'))); }
            $('detail-body').replaceChildren(list);
        } catch(e) { if(!signal.aborted) $('detail-body').replaceChildren(el('p',e.message)); }
    }
    async function refresh() {
        controller?.abort(); controller = new AbortController();
        refreshing = true; dirty = false;
        const signal = controller.signal, generation=++requestGeneration, tab=state.tab;
        $('refresh').disabled=true;
        try {
            const info = await api('info', null, signal);
            if (generation !== requestGeneration) return;
            set('bot-name', info.name || `Бот #${info.botId}`); set('schema', `Бот #${info.botId} · Схема #${info.schemaId}`);
            document.title=`${info.name || `Бот #${info.botId}`} · TBC`;
            let data, page;
            if(tab==='overview') data=await api('overview',{hours:state.hours},signal);
            if(tab==='events') data=await api('events',{hours:state.hours,before:state.cursors.at(-1),...state.eventFilter},signal);
            if(tab==='users') data=await api('users',{offset:state.userOffset,search:state.userSearch},signal);
            if(tab==='database') [data,page]=await Promise.all([api('db',null,signal),api('db/rows',{table:state.table,offset:state.dbOffset},signal)]);
            if(generation!==requestGeneration) return;
            if(tab==='overview') renderOverview(data);
            if(tab==='events') renderEvents(data);
            if(tab==='users') renderUsers(data);
            if(tab==='database') renderDatabase(data,page);
            showError(''); setConnection(streamReady); set('updated-at',`Обновлено: ${new Date().toLocaleTimeString('ru-RU')}`);
        } catch(e) { if(generation===requestGeneration && !signal.aborted) { showError(`${e.message} Последние показанные данные могут быть устаревшими.`); setConnection(false); } }
        finally {
            if(generation===requestGeneration) {
                refreshing=false; $('refresh').disabled=false;
                if(dirty) refresh();
            }
        }
    }
    async function maintain(action) {
        $('integrity').disabled=$('checkpoint').disabled=true;
        const result=$('maintenance-result'); result.hidden=false; result.textContent='Выполняется…';
        try {
            if(action==='integrity') {
                const data=await api('db/integrity');
                result.textContent=data.ok?'Проверка пройдена: quick_check = ok, нарушений внешних ключей нет.':`Найдены проблемы:\n${JSON.stringify(data,null,2)}`;
            } else {
                const data=await api('db/checkpoint',null,undefined,'POST');
                result.textContent=`Перенесено страниц: ${count(data.checkpointedPages)} из ${count(data.logPages)}. ${data.busy || data.checkpointedPages<data.logPages ? 'Часть страниц занята; можно повторить позже.' : 'Готово.'}`;
            }
            if(state.tab==='database') refresh();
        } catch(e) { result.textContent=e.message; }
        finally { $('integrity').disabled=$('checkpoint').disabled=false; }
    }
    document.querySelectorAll('[data-tab]').forEach(b=>b.addEventListener('click',()=>switchTab(b.dataset.tab)));
    document.querySelectorAll('[data-open]').forEach(b=>b.addEventListener('click',()=>switchTab(b.dataset.open)));
    document.querySelectorAll('[data-hours]').forEach(b=>b.addEventListener('click',()=>setPeriod(Number(b.dataset.hours))));
    $('period-form').addEventListener('submit',e=>{ e.preventDefault(); const hours=Number($('custom-hours').value); if(Number.isInteger(hours)&&hours>=1&&hours<=2160) setPeriod(hours); });
    $('events-form').addEventListener('submit',e=>{e.preventDefault();state.eventFilter={kind:$('event-kind').value.trim(),outcome:$('event-outcome').value,search:$('event-search').value.trim()};state.cursors=[0];refresh();});
    $('events-prev').addEventListener('click',()=>{if(state.cursors.length>1){state.cursors.pop();refresh();}});
    $('events-next').addEventListener('click',()=>{if(state.nextBefore!=null){state.cursors.push(state.nextBefore);state.nextBefore=null;refresh();}});
    $('users-form').addEventListener('submit',e=>{e.preventDefault();state.userSearch=$('user-search').value.trim();state.userOffset=0;refresh();});
    $('users-prev').addEventListener('click',()=>{state.userOffset=Math.max(0,state.userOffset-50);refresh();});
    $('users-next').addEventListener('click',()=>{if(state.userMore){state.userOffset+=50;state.userMore=false;refresh();}});
    $('db-prev').addEventListener('click',()=>{state.dbOffset=Math.max(0,state.dbOffset-50);refresh();});
    $('db-next').addEventListener('click',()=>{if(state.dbMore){state.dbOffset+=50;state.dbMore=false;refresh();}});
    $('refresh').addEventListener('click',refresh);
    $('integrity').addEventListener('click',()=>maintain('integrity'));
    $('checkpoint').addEventListener('click',()=>maintain('checkpoint'));
    $('close-detail').addEventListener('click',()=>$('event-detail').close());
    $('event-detail').addEventListener('close',()=>detailController?.abort());
    for (const id of ['events-prev','events-next','users-prev','users-next','db-prev','db-next']) $(id).disabled=true;
    // The browser reconnects EventSource itself. No timer-driven HTTP reads.
    let source, reconnect, pageHidden=false;
    function onChange() {
        streamReady=true; setConnection(true);
        // Keep historical pages stable while the user is browsing them.
        if (state.tab==='events' && state.cursors.length>1 ||
            state.tab==='users' && state.userOffset>0 ||
            state.tab==='database' && state.dbOffset>0) return;
        if(refreshing) dirty=true; else refresh();
    }
    function disconnected() {
        streamReady=false; setConnection(false);
        showError('Поток событий недоступен. Переподключаемся; показаны последние полученные данные.');
    }
    function connect() {
        if(pageHidden) return;
        source?.close();
        source = new EventSource('api/live');
        source.addEventListener('change', onChange);
        source.addEventListener('unavailable', disconnected);
        source.onerror=() => {
            disconnected();
            if(source.readyState===2 && !pageHidden) {
                source.close(); clearTimeout(reconnect);
                reconnect=setTimeout(connect,2000); // transport reconnect only
            }
        };
    }
    window.addEventListener('pagehide', () => { pageHidden=true; dirty=false; clearTimeout(reconnect); source?.close(); controller?.abort(); });
    window.addEventListener('pageshow', event => { pageHidden=false; if(event.persisted) connect(); });
    connect();
    // Manual refresh and tab/filter changes remain ordinary GET requests.
    refresh();
})();
