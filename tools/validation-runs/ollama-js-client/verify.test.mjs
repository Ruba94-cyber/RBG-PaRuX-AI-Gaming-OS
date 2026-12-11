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
        requests.push({ path: req.url, authorized: req.headers.authorization === 'Bearer ' + bearer });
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
            case '/api/generate':
                res.writeHead(200, { 'Content-Type': 'application/x-ndjson' });
                res.end([
                    { response: 'demo', done: false },
                    { response: '', done: true, done_reason: server.generateDoneReason }
                ].map(value => JSON.stringify(value)).join('\n') + '\n');
                return;
            case '/api/chat':
                res.on('close', () => { cancelled = !res.writableEnded; });
                res.writeHead(200, { 'Content-Type': 'application/x-ndjson' });
                res.write('{"message":{"content":""},"done":false}\n{"message":{"content":"demo"},"done":false}\n');
                return;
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
        assert.deepEqual(report.checks.map(row => row.status), [...Array(6).fill('PASS'), 'NOT RUN', 'NOT RUN']);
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

test('with opt-in, accepts a complete stream and actively aborts a separate open stream', async () => {
    await fixture(async ({ url, cancelled }) => {
        const { exit, report } = await invoke(url, '--live-chat');
        assert.equal(exit, 0, JSON.stringify(report));
        assert.deepEqual(report.checks.map(row => row.status), Array(8).fill('PASS'));
        assert.equal(cancelled(), true);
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

test('refuses non-loopback, implicit port and userinfo forms without opening a connection', async () => {
    for (const url of ['http://192.0.2.1:1234', 'http://127.0.0.1', 'http://127.0.0.1:80@127.0.0.1:1234']) {
        const { exit, report } = await invoke(url);
        assert.equal(exit, 2);
        assert.equal(report.status, 'BLOCKED');
    }
});
