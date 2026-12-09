import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFile, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { makeExtractor } from './worker.mjs';

const extract = await makeExtractor();
const file = fileURLToPath(new URL('./worker.mjs', import.meta.url));
const options = { encoding: 'utf8', timeout: 15_000, maxBuffer: 8 * 1024 * 1024 };

test('reads actual typed TSX declarations without executing imports, statements or nested bodies', () => {
    const source = [
        "import { widget } from './not-an-installed-dependency';",
        '// class NotADeclaration {}',
        'export interface Widget<T> { value: T; render(input: T): JSX.Element }',
        'export type Result = { ok: true };',
        'enum Colour { Blue, Red }',
        'namespace Tool { export const build = (x: number) => x + 1; }',
        'export class Viewer { item: string; render(): void {} }',
        'export const Component = () => <article>{widget.name}</article>;',
        'function outer() { function nested() {} }',
        'throw new Error("this is source text, not a program to run");',
    ].join('\n');

    const result = extract(source, '.tsx');
    assert.equal(result.status, 'ok');
    assert.deepEqual(result.declarations.map(row => row.signature), [
        'interface Widget', 'property value', 'method render', 'type Result', 'enum Colour',
        'namespace Tool', 'function build', 'class Viewer', 'property item', 'method render',
        'function Component', 'function outer',
    ]);
    assert.deepEqual(result.declarations[0], {
        name: 'Widget', signature: 'interface Widget', lineNumber: 3, column: 18
    });
});

test('indexes declared bindings with exact locations and does not index property keys', () => {
    const source = [
        'export const { key: localValue, spread, nested: { child: renamed = 3 } } = values;',
        'const [first, , [deep], ...rest] = tuple;',
        'const direct = function () {};',
        'function outside({ notIndexed }) {}',
    ].join('\n');
    const result = extract(source, '.ts');
    assert.equal(result.status, 'ok');
    assert.deepEqual(result.declarations.map(row => row.signature), [
        'variable localValue', 'variable spread', 'variable renamed',
        'variable first', 'variable deep', 'variable rest', 'function direct', 'function outside',
    ]);
    for (const row of result.declarations) {
        const line = source.split('\n')[row.lineNumber - 1];
        assert.equal(line.slice(row.column - 1, row.column - 1 + row.name.length), row.name);
    }
});

test('indexes named TypeScript accessors at identifier locations without indexing computed, private identifiers or bodies', () => {
    const source = [
        'interface Measure {',
        '    get value(): number;',
        '    set value(input: number);',
        '}',
        'class Panel {',
        '    static get readout(): number { function notIndexed(){}; return 1; }',
        '    set readout(input: number) {}',
        '    get [computed](): number { return 2; }',
        '    get #privateValue(): number { return 3; }',
        '    field = () => true;',
        '}',
    ].join('\n');
    const result = extract(source, '.ts');
    assert.equal(result.status, 'ok');
    assert.deepEqual(result.declarations.map(row => [row.signature, row.lineNumber, row.column]), [
        ['interface Measure', 1, 11],
        ['class Panel', 5, 7],
        ['property field', 10, 5],
        ['getter value', 2, 9],
        ['setter value', 3, 9],
        ['getter readout', 6, 16],
        ['setter readout', 7, 9],
    ]);
});

test('keeps old declarations rather than displacing them with new accessors at the cap', () => {
    const fields = Array.from({ length: 1022 }, (_, i) => 'field' + i + ': number;');
    const source = ['class Panel { get value(): number { return 1; } set value(input: number) {}',
        ...fields, '}'].join('\n');
    const result = extract(source, '.mts');
    assert.equal(result.status, 'ok');
    assert.equal(result.declarations.length, 1023); // One free slot does not fit a getter/setter pair.
    assert.equal(result.declarations.at(-1).signature, 'property field1021');
    assert.equal(result.declarations.some(row => row.name === 'value'), false);
});

test('refuses binding patterns that exceed declaration or nesting budgets without returning a prefix', () => {
    const entries = Array.from({ length: 1025 }, (_, i) => 'local' + i).join(', ');
    assert.deepEqual(extract('const [' + entries + '] = tuple;', '.ts'), { status: 'declaration_limit' });
    const nested = '['.repeat(18) + 'deep' + ']'.repeat(18);
    assert.deepEqual(extract('const ' + nested + ' = tuple;', '.ts'), { status: 'declaration_limit' });
});

test('accepts all four declared TS extensions and preserves source locations', () => {
    for (const extension of ['.ts', '.tsx', '.mts', '.cts']) {
        const result = extract('\nexport type Payload = Readonly<string[]>;', extension);
        assert.equal(result.status, 'ok');
        assert.equal(result.declarations[0].name, 'Payload');
        assert.equal(result.declarations[0].lineNumber, 2);
    }
});

test('refuses incomplete types, unsupported extensions and unrepresentable or over-budget source', () => {
    assert.equal(extract('interface Broken { value:', '.ts').status, 'invalid_syntax');
    assert.equal(extract('const x = 1;', '.js').status, 'invalid_request');
    assert.equal(extract('\uD800', '.ts').status, 'invalid_request');
    assert.equal(extract(' '.repeat(256 * 1024 + 1), '.tsx').status, 'source_too_large');
    const many = Array.from({ length: 1025 }, (_, i) => 'type Element' + i + ' = string;').join('\n');
    assert.equal(extract(many, '.ts').status, 'declaration_limit');
});

test('command associates results with the exact request and rejects a missing final delimiter', () => {
    const input = JSON.stringify({ schema: 1, id: 21, extension: '.ts', source: 'export type Local = string;' }) +
        '\n' + JSON.stringify({ schema: 3, id: 22, extension: '.ts', source: '' }) +
        '\n' + JSON.stringify({ schema: 1, id: 23, extension: '.cts', source: 'type NotRead = string;' });
    const child = spawnSync(process.execPath, [file], { ...options, input });
    assert.equal(child.status, 2);
    assert.equal(child.stderr, '');
    const rows = child.stdout.trim().split('\n').map(line => JSON.parse(line));
    assert.deepEqual(rows.map(row => [row.schema, row.id, row.status]), [
        [1, 21, 'ok'], [1, 22, 'invalid_request'], [1, null, 'truncated_frame']
    ]);
    assert.equal(rows[0].declarations[0].name, 'Local');
    assert.ok(!child.stdout.includes('NotRead'));
});

test('an oversized IPC frame fails without consuming the next request', () => {
    const valid = JSON.stringify({ schema: 1, id: 30, extension: '.ts', source: 'type NotRead = string;' });
    const child = spawnSync(process.execPath, [file],
        { ...options, input: ' '.repeat(2 * 1024 * 1024 + 1) + '\n' + valid + '\n' });
    assert.equal(child.status, 2);
    assert.equal(child.stderr, '');
    assert.deepEqual(JSON.parse(child.stdout), { schema: 1, id: null, status: 'frame_too_large' });
});

test('refuses a same-size modified compiler before evaluating it', async () => {
    const root = await mkdtemp(join(tmpdir(), 'parux-ts-compiler-fixture-'));
    try {
        const dependency = join(root, 'node_modules', 'typescript', 'lib');
        await mkdir(dependency, { recursive: true });
        const childScript = join(root, 'worker.mjs');
        await copyFile(file, childScript);
        const original = await readFile(new URL('./node_modules/typescript/lib/typescript.js', import.meta.url));
        original[original.length - 1] ^= 1;
        await writeFile(join(dependency, 'typescript.js'), original);
        const child = spawnSync(process.execPath, [childScript], { ...options, input: '' });
        assert.equal(child.status, 2);
        assert.equal(child.stderr, '');
        assert.deepEqual(JSON.parse(child.stdout), { schema: 1, id: null, status: 'compiler_unavailable' });
    } finally { await rm(root, { recursive: true, force: true }); }
});

test('current protocol binds successful declarations to the exact UTF-8 input', () => {
    const source = 'export type Résumé = string;\r\n';
    const input = JSON.stringify({ schema: 2, id: 31, extension: '.mts', source }) + '\n';
    const child = spawnSync(process.execPath, [file], { ...options, input });
    assert.equal(child.status, 0);
    assert.equal(child.stderr, '');
    const response = JSON.parse(child.stdout);
    assert.equal(response.schema, 2);
    assert.equal(response.id, 31);
    assert.equal(response.status, 'ok');
    assert.equal(response.sourceSha256, createHash('sha256').update(source, 'utf8').digest('hex'));
    assert.equal(response.declarations[0].name, 'Résumé');
});
