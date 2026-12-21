import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import http from 'node:http';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

const run = promisify(execFile);
const tool = fileURLToPath(new URL('./verify.mjs', import.meta.url));
const bearer = 'parux-sk-' + 'A'.repeat(43); // Synthetic fixture.
const identity = { implementation: 'PaRuX', protocol: 'ollama-compatible', schema_version: 1 };

async function invoke(host, ...args) {
    const child = await run(process.execPath, [tool, '--host', host, ...args], {
        timeout: 5000,
        env: { ...process.env, PARUX_OLLAMA_ACCEPTANCE_BEARER: bearer }
    }).catch(error => {
        if (typeof error.code === 'number') return error;
        throw error;
    });
    assert.equal(child.stderr, '');
    assert.ok(!child.stdout.includes(bearer));
    return { exit: child.code ?? 0, report: JSON.parse(child.stdout) };
}

async function fixture(work) {
    const requests = [];
    let cancelled = false;
    let redirected = false;
    const server = http.createServer(async (req, res) => {
        if (req.url === '/unexpected') redirected = true;
        const observed = { path: req.url, authorized: req.headers.authorization === 'Bearer ' + bearer };
        requests.push(observed);
        const model = 'parux-main';
        function json(status, value) {
            res.writeHead(status, { 'Content-Type': 'application/json' }).end(JSON.stringify(value));
        }
        switch (req.url) {
            case '/api/parux/capabilities':
                if (server.redirect) res.writeHead(307, { Location: '/unexpected' }).end();
                else json(200, identity);
                return;
            case '/api/tags':
            case '/api/ps': json(200, { models: [] }); return;
            case '/api/show': {
                let body = '';
                for await (const bytes of req) body += bytes;
                const name = JSON.parse(body).model;
                if (!name.trim()) json(400, { error: 'invalid' });
                else if (name !== 'parux-main') json(404, { error: 'unknown' });
                else json(200, { capabilities: ['completion'] });
                return;
            }
            case '/api/v1/conversations': json(403, { error: 'scope denied' }); return;
            case '/api/generate': {
                res.writeHead(200, { 'Content-Type': 'application/x-ndjson' });
                const frames = server.generateFrames ?? [
                    { model, response: 'demo', done: false },
                    { model, response: '', done: true, done_reason: server.generateDoneReason }
                ];
                res.end(frames.map(value => JSON.stringify(value)).join('\n') + '\n');
                return;
            }
            case '/api/chat': {
                let body = '';
                for await (const bytes of req) body += bytes;
                observed.stream = JSON.parse(body).stream;
                const message = { role: 'assistant', content: 'demo' };
                if (observed.stream === false) {
                    json(200, server.bufferedFrame ?? { model, message, done: true, done_reason: 'stop' });
                    return;
                }
                res.on('close', () => { cancelled = !res.writableEnded; });
                res.writeHead(200, { 'Content-Type': 'application/x-ndjson' });
                const frames = server.abortFrames ?? [
                    { model, message: { role: 'assistant', content: '' }, done: false },
                    { model, message, done: false }
                ];
                res.write(frames.map(value => JSON.stringify(value)).join('\n') + '\n');
                if (server.endAbortStream) res.end();
                return;
            }
            default: json(404, { error: 'unplanned path' });
        }
    });
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    try {
        await work({ url: 'http://127.0.0.1:' + server.address().port, server, requests,
            cancelled: () => cancelled, redirected: () => redirected });
    } finally { server.closeAllConnections(); await new Promise(resolve => server.close(resolve)); }
}

test('default is metadata-only and verifies response errors and credential scope', async () => {
    await fixture(async ({ url, requests }) => {
        const { exit, report } = await invoke(url);
        assert.equal(exit, 0);
        assert.deepEqual(report.checks.map(row => row.status), [...Array(6).fill('PASS'), 'NOT RUN', 'NOT RUN', 'NOT RUN']);
        assert.ok(requests.every(row => row.authorized));
        assert.ok(!requests.some(row => ['/api/chat', '/api/generate'].includes(row.path)));
    });
});

test('rejects a redirect without forwarding the provider key', async () => {
    await fixture(async ({ url, server, requests, redirected }) => {
        server.redirect = true;
        const { exit, report } = await invoke(url);
        assert.equal(exit, 2);
        assert.equal(report.status, 'BLOCKED');
        assert.equal(requests.length, 1);
        assert.equal(redirected(), false);
    });
});

test('with opt-in, accepts buffered chat and complete generation then actively aborts a separate open stream', async () => {
    await fixture(async ({ url, cancelled, requests }) => {
        const { exit, report } = await invoke(url, '--live-chat');
        assert.equal(exit, 0, JSON.stringify(report));
        assert.deepEqual(report.checks.map(row => row.status), Array(9).fill('PASS'));
        assert.equal(cancelled(), true);
        assert.deepEqual(requests.filter(row => row.path === '/api/chat').map(row => row.stream), [false, true]);
    });
});

test('completion rejects explicit failures even after visible text', async () => {
    await fixture(async ({ url, server }) => {
        for (const [reason, status] of [
            ['error', 'FAIL'], ['cancelled', 'FAIL'], ['content_filter', 'FAIL'],
            ['tool_calls', 'FAIL'], ['unrecognized', 'FAIL'], ['stop', 'PASS'], ['length', 'PASS']
        ]) {
            server.generateDoneReason = reason;
            const { exit, report } = await invoke(url, '--live-chat');
            assert.equal(report.checks.find(row => row.check === 'complete_stream')?.status, status, reason);
            assert.equal(exit, status === 'PASS' ? 0 : 1, reason);
        }
    });
});

const model = 'parux-main';
const message = { role: 'assistant', content: 'demo' };
const generated = { model, response: 'demo', done: false };
const end = { model, response: '', done: true, done_reason: 'stop' };

async function checkFailure(caseName, configure) {
    await fixture(async ({ url, server }) => {
        configure(server);
        const { exit, report } = await invoke(url, '--live-chat');
        assert.equal(report.checks.find(row => row.check === caseName)?.status, 'FAIL', JSON.stringify(report));
        assert.equal(exit, 1);
    });
}

const buffered = { model, message, done: true };
for (const [label, change] of Object.entries({
    'wrong model': { model: 'other-alias' },
    'nonterminal': { done: false },
    'invalid lifecycle': { done: 'true' },
    'explicit failure': { done_reason: 'error' },
    'empty assistant answer': { message: { role: 'assistant', content: '' } },
    'wrong message role': { message: { role: 'user', content: 'demo' } }
})) {
    test('buffered Chat refuses ' + label, () => checkFailure('buffered_chat', server => {
        server.bufferedFrame = { ...buffered, ...change };
    }));
}

for (const [label, frames] of Object.entries({
    'different terminal alias': [generated, { ...end, model: 'other-alias' }],
    'different early alias': [{ ...generated, model: 'other-alias' }, end],
    'missing early alias': [{ response: 'demo', done: false }, end],
    'nonboolean early flag': [{ ...generated, done: 0 }, end],
    'missing early flag': [{ model, response: 'demo' }, end]
})) {
    test('streamed Generate refuses ' + label, () => checkFailure('complete_stream', server => {
        server.generateFrames = frames;
    }));
}

for (const [label, early] of Object.entries({
    'other model': { model: 'other-alias', message, done: false },
    'missing alias': { message, done: false },
    'invalid earlier lifecycle': { model, message: { ...message, content: '' }, done: null },
    'wrong message role': { model, message: { ...message, role: 'user' }, done: false }
})) {
    test('abort evidence refuses ' + label, () => checkFailure('client_cancels_stream', server => {
        server.abortFrames = [early, { model, message, done: false }];
    }));
}

test('abort evidence refuses a naturally ended inactive stream', () => checkFailure('client_cancels_stream', server => {
    server.abortFrames = [{ model, message: { ...message, content: '' }, done: true }];
    server.endAbortStream = true;
}));

test('refuses non-loopback, implicit port and userinfo forms without opening a connection', async () => {
    for (const url of ['http://192.0.2.1:1234', 'http://127.0.0.1', 'http://127.0.0.1:80@127.0.0.1:1234']) {
        const { exit, report } = await invoke(url);
        assert.equal(exit, 2);
        assert.equal(report.status, 'BLOCKED');
    }
});
