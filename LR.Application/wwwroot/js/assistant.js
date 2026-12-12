// Configuration assistant drawer (top bar "Assistant" button, Shared/_Layout.cshtml).
// Loaded once in <head>: hx-boost swaps <body> on navigation, so the layout calls
// lrAssistant.init() after every swap, and the conversation lives in sessionStorage so it
// survives page changes (e.g. following a proposal's "Review & apply" link).
window.lrAssistant = (function () {
    'use strict';

    var STORE = 'lrAssistant.messages';
    var OPEN = 'lrAssistant.open';
    var MAX_STORED = 60;

    var busy = false;
    var controller = null;
    var startedAt = 0;
    var timer = null;
    var status = null; // { enabled, provider } from /api/assistant/status

    var TOOL_LABELS = {
        get_setup_status: 'setup progress', list_devices: 'devices', list_engine_installs: 'engine installs',
        list_models: 'models', list_servers: 'servers', list_presets: 'presets', get_preset: 'a preset',
        describe_preset_fields: 'preset fields', get_server_logs: 'server logs', recent_request_errors: 'request errors',
        get_gateway_settings: 'gateway settings', search_huggingface: 'Hugging Face', read_docs: 'the docs',
        propose_preset_change: 'a preset proposal', propose_server: 'a server proposal'
    };

    var SUGGESTIONS = [
        'What should I set up next?',
        'Which models fit my GPU?',
        'Why did my server fail to start?',
        'Explain this page'
    ];

    function $(id) { return document.getElementById(id); }

    function load() {
        try { return JSON.parse(sessionStorage.getItem(STORE)) || []; } catch (e) { return []; }
    }

    function save(entries) {
        sessionStorage.setItem(STORE, JSON.stringify(entries.slice(-MAX_STORED)));
    }

    // ---------- minimal, safe markdown (escape first, then a small set of constructs)

    function esc(s) {
        return String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
    }

    function inline(s) {
        s = s.replace(/`([^`]+)`/g, '<code class="px-1 rounded bg-cyber-surface text-neon-cyan">$1</code>');
        s = s.replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
        s = s.replace(/\[([^\]]+)\]\(([^)\s]+)\)/g, function (m, text, url) {
            var decoded = url.replace(/&amp;/g, '&');
            if (/^\//.test(decoded)) return '<a class="text-neon-cyan underline" href="' + url + '">' + text + '</a>';
            if (/^https?:\/\//i.test(decoded)) return '<a class="text-neon-cyan underline" href="' + url + '" target="_blank" rel="noopener noreferrer">' + text + '</a>';
            return text;
        });
        return s;
    }

    function markdown(src) {
        var out = [];
        var parts = esc(src || '').split(/```/);
        parts.forEach(function (part, i) {
            if (i % 2 === 1) {
                out.push('<pre class="text-xs bg-cyber-surface rounded p-2 overflow-x-auto my-2"><code>' + part.replace(/^[a-z]*\n/, '') + '</code></pre>');
                return;
            }
            var list = null;
            part.split('\n').forEach(function (line) {
                var bullet = /^\s*[-*] (.*)$/.exec(line);
                var number = /^\s*\d+\. (.*)$/.exec(line);
                var heading = /^#{1,4} (.*)$/.exec(line);
                if (bullet || number) {
                    var tag = bullet ? 'ul' : 'ol';
                    if (list !== tag) {
                        if (list) out.push('</' + list + '>');
                        out.push(tag === 'ul' ? '<ul class="list-disc pl-5 space-y-0.5 my-1">' : '<ol class="list-decimal pl-5 space-y-0.5 my-1">');
                        list = tag;
                    }
                    out.push('<li>' + inline((bullet || number)[1]) + '</li>');
                    return;
                }
                if (list) { out.push('</' + list + '>'); list = null; }
                if (heading) out.push('<p class="font-semibold mt-2">' + inline(heading[1]) + '</p>');
                else if (line.trim() === '') out.push('<div class="h-2"></div>');
                else out.push('<p>' + inline(line) + '</p>');
            });
            if (list) out.push('</' + list + '>');
        });
        return out.join('');
    }

    // ---------- rendering

    function proposalCard(p) {
        var changes = (p.changes || []).map(function (c) {
            return '<li><span class="text-text-secondary">' + esc(c.field) + ':</span> ' +
                (c.from != null ? '<span class="line-through text-text-secondary">' + esc(c.from) + '</span> → ' : '') +
                '<span class="text-neon-green">' + (c.to != null ? esc(c.to) : '(cleared)') + '</span></li>';
        }).join('');
        var title = p.kind === 'Server' ? 'Proposed server' : 'Proposed preset change';
        return '<div class="mt-2 rounded-lg border border-neon-cyan/30 bg-neon-cyan/5 p-3">' +
            '<p class="text-xs font-semibold uppercase tracking-wider text-neon-cyan">' + title + '</p>' +
            (p.summary ? '<p class="text-sm mt-1">' + esc(p.summary) + '</p>' : '') +
            (changes ? '<ul class="mt-1 text-xs font-mono space-y-0.5">' + changes + '</ul>' : '') +
            '<a href="' + esc(p.url) + '" class="inline-block mt-2 text-xs font-medium px-3 py-1.5 rounded-lg bg-neon-cyan/10 text-neon-cyan border border-neon-cyan/30 hover:bg-neon-cyan/20">Review &amp; apply →</a>' +
            '<p class="text-[11px] text-text-secondary mt-1">Opens the form filled in. Nothing is saved until you save it there.</p>' +
            '</div>';
    }

    function render() {
        var list = $('assistantMessages');
        if (!list) return;
        var entries = load();
        var html = [];

        if (status && !status.enabled) {
            html.push('<div class="rounded-lg border border-yellow-500/30 bg-yellow-500/10 p-3 text-sm">' +
                'The assistant isn\'t set up yet. <a href="/Features/Settings/Assistant" class="underline text-neon-cyan">Choose which model answers</a>: ' +
                'Anthropic, an OpenAI-compatible API, or one of this router\'s presets.</div>');
        } else if (entries.length === 0) {
            html.push('<p class="text-sm text-text-secondary">Ask about setting up the router, choosing models and settings for your hardware, or why something isn\'t working. ' +
                'I can look at your servers, presets, models, devices and logs. I can\'t change anything, but I can prepare changes for you to review.</p>');
            html.push('<div class="flex flex-wrap gap-2 mt-3">' + SUGGESTIONS.map(function (s) {
                return '<button type="button" data-suggestion="' + esc(s) + '" class="text-xs px-2.5 py-1.5 rounded-full border border-gray-600/40 text-text-secondary hover:text-neon-cyan hover:border-neon-cyan/40">' + esc(s) + '</button>';
            }).join('') + '</div>');
        }

        entries.forEach(function (e) {
            if (e.role === 'user') {
                html.push('<div class="flex justify-end"><div class="max-w-[85%] rounded-lg px-3 py-2 text-sm bg-neon-cyan/10 border border-neon-cyan/20 whitespace-pre-wrap">' + esc(e.content) + '</div></div>');
            } else if (e.role === 'error') {
                html.push('<div class="rounded-lg px-3 py-2 text-sm border border-red-500/30 bg-red-500/10 text-red-300">' + esc(e.content) + '</div>');
            } else {
                var tools = (e.toolCalls || []).filter(function (t) { return t.indexOf('propose_') !== 0; });
                html.push('<div class="text-sm leading-relaxed">' +
                    (tools.length ? '<p class="text-[11px] text-text-secondary mb-1">Looked at: ' + tools.map(function (t) { return esc(TOOL_LABELS[t] || t); }).join(', ') + '</p>' : '') +
                    markdown(e.content) +
                    (e.proposals || []).map(proposalCard).join('') +
                    (e.notice ? '<p class="text-xs text-yellow-300/90 mt-1">' + esc(e.notice) + '</p>' : '') +
                    '</div>');
            }
        });

        if (busy) {
            var secs = Math.round((Date.now() - startedAt) / 1000);
            html.push('<div class="flex items-center gap-2 text-xs text-text-secondary"><span class="w-2 h-2 rounded-full bg-neon-cyan animate-pulse"></span>' +
                'Thinking' + (secs >= 3 ? ' · ' + secs + 's' : '') +
                ' <button type="button" data-action="cancel" class="underline hover:text-neon-cyan">Stop</button></div>');
        }

        list.innerHTML = html.join('');
        list.scrollTop = list.scrollHeight;

        var input = $('assistantInput');
        var send = $('assistantSend');
        var disabled = busy || (status && !status.enabled);
        if (input) input.disabled = !!disabled;
        if (send) send.disabled = !!disabled;
        var provider = $('assistantProvider');
        if (provider) provider.textContent = status && status.provider ? status.provider : '';
    }

    // ---------- actions

    function historyFor(entries) {
        return entries.filter(function (e) { return e.role === 'user' || e.role === 'assistant'; }).map(function (e) {
            var content = e.content || '';
            // Remind the model of proposals it already made (the cards aren't part of its text).
            (e.proposals || []).forEach(function (p) { content += '\n\n[Proposal shown to the user: ' + (p.summary || p.kind) + ']'; });
            return { role: e.role, content: content || '(no reply)' };
        });
    }

    async function send(text) {
        text = (text || '').trim();
        if (!text || busy) return;
        var entries = load();
        entries.push({ role: 'user', content: text });
        save(entries);

        busy = true;
        startedAt = Date.now();
        controller = new AbortController();
        timer = setInterval(render, 1000);
        render();

        try {
            var resp = await fetch('/api/assistant/chat', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                signal: controller.signal,
                body: JSON.stringify({
                    messages: historyFor(entries),
                    page: { path: location.pathname + location.search, title: (document.title || '').split(' — ')[0] }
                })
            });
            var data = await resp.json().catch(function () { return {}; });
            entries = load();
            if (!resp.ok || data.error) {
                entries.push({ role: 'error', content: data.error || ('The assistant request failed (' + resp.status + ').') });
            } else {
                entries.push({
                    role: 'assistant', content: data.reply || '', toolCalls: data.toolCalls || [],
                    proposals: data.proposals || [], notice: data.notice || null
                });
            }
        } catch (err) {
            entries = load();
            entries.push({ role: 'error', content: err.name === 'AbortError' ? 'Stopped.' : 'Couldn\'t reach the router: ' + err.message });
        } finally {
            busy = false;
            clearInterval(timer);
            save(entries);
            render();
            var input = $('assistantInput');
            if (input && !$('assistantDrawer').classList.contains('hidden')) input.focus();
        }
    }

    async function refreshStatus() {
        try {
            var resp = await fetch('/api/assistant/status', { cache: 'no-store' });
            status = await resp.json();
        } catch (e) {
            status = null;
        }
        render();
    }

    function toggle(open) {
        var drawer = $('assistantDrawer');
        var btn = $('assistantToggle');
        if (!drawer) return;
        var isOpen = !drawer.classList.contains('hidden');
        if (open === undefined) open = !isOpen;
        if (open === isOpen) return;
        if (open && typeof window.toggleHelp === 'function' && !$('helpDrawer').hidden) window.toggleHelp(false);
        drawer.classList.toggle('hidden', !open);
        drawer.classList.toggle('flex', open);
        if (btn) btn.setAttribute('aria-expanded', String(open));
        sessionStorage.setItem(OPEN, open ? '1' : '');
        if (open) {
            refreshStatus();
            var input = $('assistantInput');
            if (input) input.focus();
        } else if (btn) {
            btn.focus();
        }
    }

    function reset() {
        if (controller) controller.abort();
        sessionStorage.removeItem(STORE);
        render();
    }

    function init() {
        var drawer = $('assistantDrawer');
        if (!drawer) return;

        $('assistantForm').addEventListener('submit', function (e) {
            e.preventDefault();
            var input = $('assistantInput');
            var text = input.value;
            input.value = '';
            send(text);
        });
        $('assistantInput').addEventListener('keydown', function (e) {
            if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
                e.preventDefault();
                $('assistantForm').requestSubmit();
            }
        });
        $('assistantMessages').addEventListener('click', function (e) {
            var s = e.target.closest('[data-suggestion]');
            if (s) send(s.dataset.suggestion);
            if (e.target.closest('[data-action="cancel"]') && controller) controller.abort();
        });

        if (sessionStorage.getItem(OPEN) === '1') {
            drawer.classList.remove('hidden');
            drawer.classList.add('flex');
            $('assistantToggle').setAttribute('aria-expanded', 'true');
            refreshStatus();
        }
        render();
    }

    return { init: init, toggle: toggle, reset: reset };
})();
