import { once } from 'node:events';
import { createHash } from 'node:crypto';
import { constants as fsFlags } from 'node:fs';
import { open } from 'node:fs/promises';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { createContext, Script } from 'node:vm';

const compilerVersion = '6.0.3';
const compilerBytes = 9_144_216;
const compilerSha256 = '569177652966bd528c319171c7dd22860dbf72bde116cbc4f644f1d02bb12e39';
const compilerFile = new URL('./node_modules/typescript/lib/typescript.js', import.meta.url);

const originalSchema = 1;
const boundSchema = 2;
const maxFrameBytes = 2 * 1024 * 1024;
const maxCharacters = 256 * 1024;
const maxDeclarations = 1024;
const maxName = 240;
const allowedExtensions = new Set(['.ts', '.tsx', '.mts', '.cts']);
const decoder = new TextDecoder('utf-8', { fatal: true });

async function verifiedCompilerText() {
    const file = await open(compilerFile,
        fsFlags.O_RDONLY | (fsFlags.O_NONBLOCK ?? 0) | (fsFlags.O_NOFOLLOW ?? 0));
    try {
        const stat = await file.stat();
        if (!stat.isFile() || stat.size !== compilerBytes) throw new Error('Unsupported compiler input');
        const bytes = Buffer.allocUnsafe(compilerBytes);
        let offset = 0;
        while (offset < bytes.length) {
            const read = await file.read(bytes, offset, bytes.length - offset, offset);
            if (read.bytesRead === 0) throw new Error('Incomplete compiler input');
            offset += read.bytesRead;
        }
        if ((await file.read(Buffer.alloc(1), 0, 1, bytes.length)).bytesRead !== 0 ||
            createHash('sha256').update(bytes).digest('hex') !== compilerSha256)
            throw new Error('Unverified compiler input');
        return decoder.decode(bytes);
    } finally { await file.close(); }
}

// This function runs with only the pinned compiler and source text. It
// never creates a Program, resolves imports, or runs the indexed source.
function collectDeclarations(ts, source, extension, declarationLimit, nameLimit) {
    const sourceFile = ts.createSourceFile('input' + extension, source, ts.ScriptTarget.Latest,
        false, extension === '.tsx' ? ts.ScriptKind.TSX : ts.ScriptKind.TS);
    if (!Array.isArray(sourceFile.parseDiagnostics) || sourceFile.parseDiagnostics.length)
        return { status: 'invalid_syntax' };

    const declarations = [];
    const accessors = [];
    let accessorOverflow = false;
    const seen = new Set();
    let exceeded = false;
    function add(name, kind) {
        if (!name || !ts.isIdentifier(name) || name.text.length > nameLimit) return;
        const { line, character } = sourceFile.getLineAndCharacterOfPosition(name.getStart(sourceFile));
        const key = JSON.stringify([name.text, kind, line, character]);
        if (seen.has(key)) return;
        if (declarations.length >= declarationLimit) { exceeded = true; return; }
        seen.add(key);
        declarations.push({ name: name.text, signature: kind + ' ' + name.text, lineNumber: line + 1, column: character + 1 });
    }
    function deferAccessor(member, kind) {
        const name = member.name;
        if (!ts.isIdentifier(name) || name.text.length > nameLimit) return;
        if (accessors.length >= declarationLimit) { accessorOverflow = true; return; }
        accessors.push({ name, kind });
    }
    function addBinding(name, depth) {
        if (exceeded) return;
        if (depth > 16) { exceeded = true; return; }
        if (ts.isIdentifier(name)) {
            add(name, 'variable');
        } else if (ts.isObjectBindingPattern(name) || ts.isArrayBindingPattern(name)) {
            for (const element of name.elements) {
                if (exceeded) break;
                // Index introduced identifiers, not property keys, omitted
                // array slots, destructuring initializers, or parameter names.
                if (ts.isBindingElement(element)) addBinding(element.name, depth + 1);
            }
        }
    }
    function visit(node, depth) {
        if (exceeded) return;
        if (depth > 16) { exceeded = true; return; }
        if (ts.isFunctionDeclaration(node)) add(node.name, 'function');
        else if (ts.isClassDeclaration(node) || ts.isInterfaceDeclaration(node)) {
            add(node.name, ts.isClassDeclaration(node) ? 'class' : 'interface');
            for (const member of node.members) {
                if (exceeded) break;
                if (ts.isMethodDeclaration(member) || ts.isMethodSignature(member)) add(member.name, 'method');
                else if (ts.isPropertyDeclaration(member) || ts.isPropertySignature(member)) add(member.name, 'property');
                else if (ts.isGetAccessorDeclaration(member)) deferAccessor(member, 'getter');
                else if (ts.isSetAccessorDeclaration(member)) deferAccessor(member, 'setter');
            }
        } else if (ts.isTypeAliasDeclaration(node)) add(node.name, 'type');
        else if (ts.isEnumDeclaration(node)) add(node.name, 'enum');
        else if (ts.isModuleDeclaration(node) && ts.isIdentifier(node.name)) {
            add(node.name, 'namespace');
            if (node.body && ts.isModuleBlock(node.body))
                for (const statement of node.body.statements) visit(statement, depth + 1);
            else if (node.body && ts.isModuleDeclaration(node.body)) visit(node.body, depth + 1);
        } else if (ts.isVariableStatement(node)) {
            for (const declaration of node.declarationList.declarations) {
                if (exceeded) break;
                const init = declaration.initializer;
                if (ts.isIdentifier(declaration.name) && init &&
                    (ts.isArrowFunction(init) || ts.isFunctionExpression(init))) {
                    add(declaration.name, 'function');
                } else {
                    addBinding(declaration.name, depth);
                }
            }
        }
    }
    for (const statement of sourceFile.statements) visit(statement, 0);
    if (exceeded) return { status: 'declaration_limit' };
    // Appending must not displace an epoch-2 declaration or return a
    // partial group of new members when the supplementary rows do not fit.
    if (!accessorOverflow && accessors.length <= declarationLimit - declarations.length)
        for (const accessor of accessors) add(accessor.name, accessor.kind);
    return { status: 'ok', declarations };
}

export async function makeExtractor() {
    // Execute only publisher bytes already checked above, not a second file
    // read and never workspace input. This context does not provide Node
    // process, require, filesystem or module-loading functions.
    const context = createContext(Object.create(null), {
        codeGeneration: { strings: false, wasm: false }
    });
    new Script('var module = { exports: {} };').runInContext(context, { timeout: 1_000 });
    new Script(await verifiedCompilerText(), { filename: 'typescript-6.0.3.js' })
        .runInContext(context, { timeout: 10_000 });
    const version = new Script('module.exports.version').runInContext(context, { timeout: 1_000 });
    if (version !== compilerVersion) throw new Error('Unexpected compiler version');
    const project = new Script('(' + collectDeclarations.toString() +
        ')(module.exports, source, extension, ' + maxDeclarations + ', ' + maxName + ')');
    return (source, extension) => {
        if (!allowedExtensions.has(extension) || typeof source !== 'string' || !source.isWellFormed())
            return { status: 'invalid_request' };
        if (source.length > maxCharacters) return { status: 'source_too_large' };

        context.source = source;
        context.extension = extension;
        try {
            const result = project.runInContext(context, { timeout: 500 });
            if (result.status !== 'ok') return { status: result.status };
            return { status: 'ok', declarations: Array.from(result.declarations, row => ({
                name: row.name, signature: row.signature, lineNumber: row.lineNumber, column: row.column
            })) };
        } catch {
            // Diagnostics may contain untrusted text; never forward them.
            return { status: 'parser_limit_or_failure' };
        } finally {
            context.source = undefined;
            context.extension = undefined;
        }
    };
}

async function reply(schema, id, result) {
    if (!process.stdout.write(JSON.stringify({ schema, id, ...result }) + '\n'))
        await once(process.stdout, 'drain');
}

async function runWorker() {
    const extract = await makeExtractor();
    const frame = Buffer.allocUnsafe(maxFrameBytes);
    let used = 0;
    for await (const chunk of process.stdin) {
        let start = 0;
        while (start < chunk.length) {
            const newline = chunk.indexOf(10, start);
            const end = newline === -1 ? chunk.length : newline;
            if (end - start > frame.length - used) {
                await reply(originalSchema, null, { status: 'frame_too_large' });
                process.exitCode = 2;
                return;
            }
            chunk.copy(frame, used, start, end);
            used += end - start;
            if (newline === -1) break;
            const data = frame.subarray(0, used);
            used = 0;
            start = end + 1;
            let request;
            try { request = JSON.parse(decoder.decode(data)); } catch {}
            const id = Number.isSafeInteger(request?.id) && request.id >= 1 ? request.id : null;
            const requestedSchema = request?.schema === boundSchema ? boundSchema : originalSchema;
            if (id === null || request.schema !== requestedSchema || Object.keys(request).length !== 4)
                await reply(requestedSchema, id, { status: 'invalid_request' });
            else {
                const result = extract(request.source, request.extension);
                if (requestedSchema === boundSchema && result.status === 'ok')
                    result.sourceSha256 = createHash('sha256').update(request.source, 'utf8').digest('hex');
                await reply(requestedSchema, id, result);
            }
        }
    }
    if (used !== 0) {
        await reply(originalSchema, null, { status: 'truncated_frame' });
        process.exitCode = 2;
    }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
    try { await runWorker(); }
    catch {
        process.exitCode = 2;
        await reply(originalSchema, null, { status: 'compiler_unavailable' });
    }
}
