#!/usr/bin/env node
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const REPO_ROOT = fileURLToPath(new URL('../../', import.meta.url));
const DEFAULT_RENDER_URL = 'https://lucky5-v8-qa.onrender.com';

const REDACT_PATTERNS = [
    // Embedded URL credentials: https://user:pass@host, postgres://user:pass@host, redis://:pass@host
    /([a-z][a-z0-9+.-]*:\/\/)([^/\s@:?#]+(?::[^/\s@?#]*)?@)/gi,
    // Authorization headers (Bearer, Basic, Token, etc.)
    /(Authorization\s*[:=]\s*["']?(?:Bearer|Basic|Token)\s+)([A-Za-z0-9._~+/=-]{6,})/gi,
    /(Bearer\s+)([A-Za-z0-9._~+/=-]{8,})/gi,
    /(Basic\s+)([A-Za-z0-9+/=]{8,})/gi,
    // GitHub classic & fine-grained tokens
    /\b(?:gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,})\b/g,
    // Bare JWTs (three base64url segments starting with eyJ)
    /\beyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b/g,
    // JSON-quoted secret keys (including hyphenated and values containing spaces)
    /("(?:[a-z0-9_.-]*(?:password|passwd|secret|token|signing[_-]?key|api[_-]?key|authorization|cookie|private[_-]?key|connection[_-]?string|deck|unrevealed[_-]?cards)[a-z0-9_.-]*)"\s*:\s*")([^"]+)(")/gi,
    // JSON array secret/deck fields (e.g., "deck": ["AS","KH"])
    /("(?:[a-z0-9_.-]*(?:deck|unrevealed[_-]?cards|card[_-]?shoe)[a-z0-9_.-]*)"\s*:\s*)\[[^\]]*\]/gi,
    // Key=value / key: value secrets (quoted or unquoted, including hyphenated headers like x-api-key)
    /((?:[a-z0-9_.-]*(?:password|passwd|secret|token|signing[_-]?key|api[_-]?key|cookie|private[_-]?key))[ \t]*[:=][ \t]*)(?:"([^"\r\n]+)"|'([^'\r\n]+)'|([^\s"',;}{]{4,}))/gi,
    // Connection string passwords
    /((?:Password|Pwd)\s*=\s*)([^;\s"']+)/gi,
    // Email addresses (player PII)
    /\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b/g,
    // International phone numbers (e.g., +961-70-123456)
    /(?<!\d)\+\d{1,3}[\s.-]?\d{2,4}[\s.-]?\d{3,4}[\s.-]?\d{2,4}(?!\d)/g,
    // Local OS user home paths (Windows and Unix)
    /([A-Za-z]:\\Users\\)([^\\\s"']+)/g,
    /(\/(?:Users|home)\/)([^/\s"']+)/g
];

export function redactText(input) {
    if (typeof input !== 'string' || input.length === 0) return '';
    let out = input;
    for (const pattern of REDACT_PATTERNS) {
        out = out.replace(pattern, (...args) => {
            // args = [match, ...groups, offset, string]
            const groupCount = args.length - 3;
            if (groupCount === 3 && typeof args[3] === 'string' && args[3] === '"') {
                return `${args[1]}[REDACTED]${args[3]}`;
            }
            if (groupCount === 4 && typeof args[1] === 'string') {
                if (args[2] !== undefined) return `${args[1]}"[REDACTED]"`;
                if (args[3] !== undefined) return `${args[1]}'[REDACTED]'`;
                return `${args[1]}[REDACTED]`;
            }
            if (groupCount === 2 && typeof args[1] === 'string') {
                if (args[2]?.endsWith?.('@')) return `${args[1]}[REDACTED]@`;
                return `${args[1]}[REDACTED]`;
            }
            if (groupCount === 1 && typeof args[1] === 'string') {
                return `${args[1]}"[REDACTED]"`;
            }
            return '[REDACTED]';
        });
    }
    return out;
}

export function resolveNpmCommand() {
    if (process.platform === 'win32') {
        const npmCli = join(dirname(process.execPath), 'node_modules', 'npm', 'bin', 'npm-cli.js');
        if (existsSync(npmCli)) {
            return { program: process.execPath, prefixArgs: [npmCli], shell: false };
        }
        return { program: process.env.ComSpec || 'cmd.exe', prefixArgs: ['/d', '/s', '/c', 'npm.cmd'], shell: false };
    }
    return { program: 'npm', prefixArgs: [], shell: false };
}

export function resolveChromeFallback(env = process.env, platform = process.platform) {
    if (env.LUCKY5_CHROME_PATH && existsSync(env.LUCKY5_CHROME_PATH)) {
        return env.LUCKY5_CHROME_PATH;
    }
    const candidates = platform === 'win32'
        ? [
            'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe',
            'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe'
        ]
        : platform === 'darwin'
            ? [
                '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
                '/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge'
            ]
            : [
                '/usr/bin/chromium',
                '/usr/bin/chromium-browser',
                '/usr/bin/google-chrome'
            ];
    return candidates.find((candidate) => existsSync(candidate)) || null;
}

export function resolveDotnetBinary(env = process.env) {
    const exeName = process.platform === 'win32' ? 'dotnet.exe' : 'dotnet';
    const candidates = [];
    if (env.LUCKY5_DOTNET) candidates.push(env.LUCKY5_DOTNET);
    if (env.DOTNET_ROOT) candidates.push(join(env.DOTNET_ROOT, exeName));
    const homeDotnet = join(homedir(), '.dotnet', exeName);
    if (existsSync(homeDotnet)) candidates.push(homeDotnet);
    candidates.push('dotnet');

    for (const candidate of candidates) {
        const probe = spawnSync(candidate, ['--version'], {
            cwd: REPO_ROOT,
            encoding: 'utf8',
            stdio: 'pipe',
            timeout: 10000
        });
        if (probe.status === 0 && probe.stdout.trim()) {
            return { binary: candidate, version: probe.stdout.trim().split(/\r?\n/)[0] };
        }
    }
    return { binary: 'dotnet', version: 'unavailable' };
}

function runCommand(label, program, args, options = {}) {
    const startedAt = new Date().toISOString();
    const startMs = Date.now();
    const result = spawnSync(program, args, {
        cwd: options.cwd || REPO_ROOT,
        encoding: 'utf8',
        stdio: 'pipe',
        shell: false,
        timeout: options.timeoutMs ?? 180000,
        env: options.env ?? process.env
    });
    const durationMs = Date.now() - startMs;
    const exitCode = result.error ? 1 : (result.status ?? (result.signal ? 1 : 0));
    const stdout = redactText(result.stdout || '');
    const stderr = redactText(result.error ? `${result.error.message}\n${result.stderr || ''}` : (result.stderr || ''));
    const displayCmd = options.displayCommand || [program, ...args].join(' ');
    return {
        label,
        command: redactText(displayCmd),
        exit_code: exitCode,
        ok: exitCode === 0,
        started_at_utc: startedAt,
        duration_ms: durationMs,
        stdout_tail: stdout.split(/\r?\n/).slice(-40).join('\n').trim(),
        stderr_tail: stderr.split(/\r?\n/).slice(-30).join('\n').trim(),
        raw_stdout: stdout,
        raw_stderr: stderr
    };
}

function runNpm(label, npmArgs, options = {}) {
    const npm = resolveNpmCommand();
    return runCommand(label, npm.program, [...npm.prefixArgs, ...npmArgs], {
        ...options,
        displayCommand: ['npm', ...npmArgs].join(' ')
    });
}

export function parseNodeTestSummary(output) {
    if (typeof output !== 'string' || !output) return null;
    const readLast = (key) => {
        const pattern = new RegExp(`^\\s*(?:ℹ|#|i)\\s+${key}\\s+(\\d+)\\s*$`, 'gm');
        let last = null;
        for (const match of output.matchAll(pattern)) {
            last = Number.parseInt(match[1], 10);
        }
        return last;
    };
    const total = readLast('tests');
    const passed = readLast('pass');
    const failed = readLast('fail');
    const skipped = readLast('skipped');
    if (total === null && passed === null && failed === null) return null;
    return { total, passed, failed, skipped };
}

export function parseDotnetTestSummary(output) {
    if (typeof output !== 'string' || !output) return null;
    const pattern = /Failed:\s*(\d+),\s*Passed:\s*(\d+),\s*Skipped:\s*(\d+),\s*Total:\s*(\d+)/gi;
    let found = false;
    let failed = 0;
    let passed = 0;
    let skipped = 0;
    let total = 0;
    for (const match of output.matchAll(pattern)) {
        found = true;
        failed += Number.parseInt(match[1], 10);
        passed += Number.parseInt(match[2], 10);
        skipped += Number.parseInt(match[3], 10);
        total += Number.parseInt(match[4], 10);
    }
    return found ? { failed, passed, skipped, total } : null;
}

export function runWriteProbe(directory = REPO_ROOT) {
    const probePath = join(directory, `.agent-write-probe-${process.pid}-${Date.now()}`);
    const startedAt = new Date().toISOString();
    const startMs = Date.now();
    try {
        writeFileSync(probePath, 'ok\n', 'utf8');
        const content = readFileSync(probePath, 'utf8');
        rmSync(probePath, { force: true });
        return {
            label: 'write_probe',
            command: 'test -w . && touch .agent-write-probe && rm .agent-write-probe',
            exit_code: content.trim() === 'ok' ? 0 : 1,
            ok: content.trim() === 'ok',
            started_at_utc: startedAt,
            duration_ms: Date.now() - startMs,
            stdout_tail: 'writable',
            stderr_tail: ''
        };
    } catch (error) {
        try { rmSync(probePath, { force: true }); } catch (_) { /* ignore */ }
        return {
            label: 'write_probe',
            command: 'test -w . && touch .agent-write-probe && rm .agent-write-probe',
            exit_code: 1,
            ok: false,
            started_at_utc: startedAt,
            duration_ms: Date.now() - startMs,
            stdout_tail: '',
            stderr_tail: redactText(String(error?.message || error))
        };
    }
}

export async function probeRenderQa(baseUrl = DEFAULT_RENDER_URL, timeoutMs = 15000, fetchImpl = fetch) {
    const normalized = redactText(String(baseUrl || DEFAULT_RENDER_URL).replace(/\/$/, ''));
    const rawBase = String(baseUrl || DEFAULT_RENDER_URL).replace(/\/$/, '');
    const result = {
        url: normalized,
        checked_at_utc: new Date().toISOString(),
        health_live: { status: null, ok: false, body: '' },
        health_ready: { status: null, ok: false, body: '' },
        version_endpoint: { status: null, ok: false, content_type: '', reason: '', deployed_sha: null, payload: null },
        deployed_sha: null
    };

    const fetchText = async (path) => {
        try {
            const response = await fetchImpl(`${rawBase}${path}`, { signal: AbortSignal.timeout(timeoutMs) });
            const fullBody = redactText(await response.text());
            const contentType = response.headers?.get?.('content-type') || '';
            return {
                status: response.status,
                ok: response.ok,
                contentType,
                fullBody,
                body: fullBody.slice(0, 512)
            };
        } catch (error) {
            return {
                status: null,
                ok: false,
                contentType: '',
                fullBody: '',
                body: redactText(String(error?.message || error))
            };
        }
    };

    const live = await fetchText('/health/live');
    result.health_live = { status: live.status, ok: live.ok, body: live.body };
    const ready = await fetchText('/health/ready');
    result.health_ready = { status: ready.status, ok: ready.ok, body: ready.body };

    const ver = await fetchText('/health/version');
    result.version_endpoint.status = ver.status;
    result.version_endpoint.content_type = ver.contentType;
    if (!ver.ok) {
        result.version_endpoint.reason = ver.status === null ? 'network_error' : `http_${ver.status}`;
    } else if (!ver.contentType.toLowerCase().includes('application/json')) {
        result.version_endpoint.reason = 'non_json_response';
    } else if (ver.fullBody) {
        try {
            const parsed = JSON.parse(ver.fullBody);
            result.version_endpoint.ok = true;
            result.version_endpoint.reason = 'ok';
            result.version_endpoint.payload = parsed;
            const sha = parsed.commitSha || parsed.commit_sha || parsed.sha || parsed.gitSha || null;
            if (typeof sha === 'string' && sha.trim()) {
                result.version_endpoint.deployed_sha = sha.trim();
                result.deployed_sha = sha.trim();
            }
        } catch (_) {
            result.version_endpoint.ok = false;
            result.version_endpoint.reason = 'invalid_json';
            result.version_endpoint.payload = null;
        }
    } else {
        result.version_endpoint.reason = 'empty_body';
    }

    return result;
}

function getToolVersion(program, args) {
    const res = spawnSync(program, args, {
        cwd: REPO_ROOT,
        encoding: 'utf8',
        stdio: 'pipe',
        shell: false,
        timeout: 10000
    });
    return res.status === 0 ? res.stdout.trim().split(/\r?\n/)[0] : 'unavailable';
}

function getNpmVersion() {
    const npm = resolveNpmCommand();
    return getToolVersion(npm.program, [...npm.prefixArgs, '--version']);
}

function stripRaw(step) {
    const { raw_stdout, raw_stderr, ...clean } = step;
    return clean;
}

function ensureWithinRepo(targetPath, flagName) {
    const resolved = resolve(REPO_ROOT, targetPath);
    const rel = relative(REPO_ROOT, resolved);
    if (rel.startsWith('..') || resolve(rel) === rel) {
        throw new Error(`${flagName} must stay within the repository worktree: ${targetPath}`);
    }
    return resolved;
}

export function parseArgs(argv) {
    const options = {
        mode: 'evidence',
        outDir: '',
        skipNpmCi: false,
        skipFetch: false,
        skipDotnet: false,
        skipRegression: false,
        skipRender: false,
        baseRef: 'origin/main',
        renderUrl: process.env.LUCKY5_RENDER_QA_URL || DEFAULT_RENDER_URL,
        browserEvidence: []
    };
    const nextValue = (flag, index) => {
        const value = argv[index + 1];
        if (!value || value.startsWith('--')) {
            throw new Error(`Flag ${flag} requires a value`);
        }
        return value;
    };
    for (let i = 0; i < argv.length; i++) {
        const arg = argv[i];
        switch (arg) {
            case '--mode': options.mode = nextValue(arg, i++); break;
            case '--out': options.outDir = nextValue(arg, i++); break;
            case '--base-ref': options.baseRef = nextValue(arg, i++); break;
            case '--render-url': options.renderUrl = nextValue(arg, i++); break;
            case '--browser-evidence': options.browserEvidence.push(nextValue(arg, i++)); break;
            case '--skip-npm-ci': options.skipNpmCi = true; break;
            case '--skip-fetch': options.skipFetch = true; break;
            case '--skip-dotnet': options.skipDotnet = true; break;
            case '--skip-regression': options.skipRegression = true; break;
            case '--skip-render': options.skipRender = true; break;
            default:
                throw new Error(`Unknown flag: ${arg}`);
        }
    }
    return options;
}

export async function runEvidencePipeline(argv = process.argv.slice(2)) {
    const options = parseArgs(argv);
    const dotnet = resolveDotnetBinary();
    const commands = [];

    if (!options.skipFetch) {
        commands.push(runCommand('git_fetch_origin_main', 'git', ['fetch', 'origin', 'main']));
    }
    commands.push(runCommand('git_remote_v', 'git', ['remote', '-v']));

    const headStep = runCommand('git_rev_parse_head', 'git', ['rev-parse', 'HEAD']);
    commands.push(headStep);
    const commitSha = headStep.raw_stdout.trim();
    const shortSha = commitSha.slice(0, 12) || 'unknown';

    const branchStep = runCommand('git_branch', 'git', ['rev-parse', '--abbrev-ref', 'HEAD']);
    commands.push(branchStep);
    const branch = branchStep.raw_stdout.trim() || 'detached';

    commands.push(runCommand('git_status', 'git', ['status', '--short', '--branch']));
    commands.push(runWriteProbe(REPO_ROOT));
    commands.push(runCommand('lucky5_doctor', process.execPath, ['tools/agents/lucky5.mjs', 'doctor'], {
        displayCommand: 'node tools/agents/lucky5.mjs doctor'
    }));

    if (!options.skipNpmCi) {
        commands.push(runNpm('npm_ci', ['ci', '--no-audit', '--no-fund'], {
            timeoutMs: 300000,
            env: { ...process.env, PUPPETEER_SKIP_CHROMIUM_DOWNLOAD: '1' }
        }));
    }

    const npmTestStep = runNpm('npm_test', ['test'], { timeoutMs: 120000 });
    commands.push(npmTestStep);
    const frontendSummary = parseNodeTestSummary(`${npmTestStep.raw_stdout}\n${npmTestStep.raw_stderr}`);

    let dotnetTestSummary = null;
    let dotnetBuildOk = null;
    let dotnetRegressionOk = null;
    if (!options.skipDotnet) {
        if (dotnet.version === 'unavailable') {
            dotnetBuildOk = false;
            commands.push({
                label: 'dotnet_sdk_check',
                command: 'dotnet --version',
                exit_code: 1,
                ok: false,
                started_at_utc: new Date().toISOString(),
                duration_ms: 0,
                stdout_tail: '',
                stderr_tail: 'Compatible .NET SDK is unavailable; install SDK matching global.json or pass --skip-dotnet explicitly.'
            });
        } else {
            const buildStep = runCommand('dotnet_build', dotnet.binary, ['build', 'server/Lucky5.sln'], {
                timeoutMs: 300000,
                displayCommand: 'dotnet build server/Lucky5.sln'
            });
            commands.push(buildStep);
            dotnetBuildOk = buildStep.ok;
            if (buildStep.ok) {
                const testStep = runCommand('dotnet_test', dotnet.binary, ['test', 'server/Lucky5.sln', '--no-build'], {
                    timeoutMs: 300000,
                    displayCommand: 'dotnet test server/Lucky5.sln --no-build'
                });
                commands.push(testStep);
                dotnetTestSummary = parseDotnetTestSummary(`${testStep.raw_stdout}\n${testStep.raw_stderr}`);

                if (!options.skipRegression) {
                    const regStep = runCommand(
                        'dotnet_regression',
                        dotnet.binary,
                        ['run', '--project', 'server/tests/Lucky5.Tests/Lucky5.Tests.csproj', '--no-build'],
                        {
                            timeoutMs: 300000,
                            displayCommand: 'dotnet run --project server/tests/Lucky5.Tests/Lucky5.Tests.csproj --no-build'
                        }
                    );
                    commands.push(regStep);
                    dotnetRegressionOk = regStep.ok;
                }
            }
        }
    }

    const diffStep = runCommand('git_changed_files', 'git', ['diff', '--name-only', `${options.baseRef}...HEAD`]);
    const stagedStep = runCommand('git_staged_diff', 'git', ['diff', '--cached', '--name-only']);
    const trackedWorkingStep = runCommand('git_working_diff', 'git', ['diff', '--name-only']);
    const untrackedStep = runCommand('git_untracked', 'git', ['ls-files', '--others', '--exclude-standard']);
    if (!diffStep.ok) commands.push(diffStep);
    if (!stagedStep.ok) commands.push(stagedStep);
    if (!trackedWorkingStep.ok) commands.push(trackedWorkingStep);
    if (!untrackedStep.ok) commands.push(untrackedStep);

    const changedFilesSet = new Set([
        ...diffStep.raw_stdout.split(/\r?\n/),
        ...stagedStep.raw_stdout.split(/\r?\n/),
        ...trackedWorkingStep.raw_stdout.split(/\r?\n/),
        ...untrackedStep.raw_stdout.split(/\r?\n/)
    ].map((s) => s.trim()).filter(Boolean));
    const changedFiles = [...changedFilesSet].sort();

    const renderQa = options.skipRender
        ? { url: redactText(options.renderUrl), skipped: true }
        : await probeRenderQa(options.renderUrl);

    const runTimestamp = new Date().toISOString().replace(/[:.]/g, '-');
    const outDir = options.outDir
        ? ensureWithinRepo(options.outDir, '--out')
        : resolve(REPO_ROOT, join('artifacts', 'evidence', `${runTimestamp}-${shortSha}`));
    mkdirSync(outDir, { recursive: true });

    const browserArtifacts = options.browserEvidence
        .filter(Boolean)
        .map((entry) => {
            const safePath = ensureWithinRepo(entry, '--browser-evidence');
            return { path: relative(REPO_ROOT, safePath).replaceAll('\\', '/'), exists: existsSync(safePath) };
        });

    const evidence = {
        schema_version: 'lucky5.evidence.v1',
        generated_at_utc: new Date().toISOString(),
        mode: options.mode,
        worktree_root: redactText(REPO_ROOT),
        commit_sha: commitSha,
        short_sha: shortSha,
        branch,
        base_ref: options.baseRef,
        tool_versions: {
            node: process.version,
            npm: getNpmVersion(),
            git: getToolVersion('git', ['--version']),
            dotnet: dotnet.version,
            python: getToolVersion('python', ['--version'])
        },
        changed_files: changedFiles,
        commands: commands.map(stripRaw),
        test_summaries: {
            frontend: frontendSummary,
            dotnet_build_ok: dotnetBuildOk,
            dotnet: dotnetTestSummary,
            dotnet_regression_ok: dotnetRegressionOk
        },
        browser_evidence: browserArtifacts,
        render_qa: renderQa,
        all_commands_ok: commands.every((step) => step.ok)
    };

    const evidencePath = join(outDir, 'evidence.json');
    writeFileSync(evidencePath, `${JSON.stringify(evidence, null, 2)}\n`, 'utf8');

    const summaryLines = [
        `# Lucky5 Run Evidence (${shortSha})`,
        '',
        `- Branch: \`${branch}\``,
        `- Commit: \`${commitSha}\``,
        `- Node: \`${evidence.tool_versions.node}\` | npm: \`${evidence.tool_versions.npm}\` | .NET: \`${evidence.tool_versions.dotnet}\``,
        `- Changed files: ${changedFiles.length}`,
        `- Render QA: ${renderQa.url} (live=${renderQa.health_live?.status ?? 'skipped'}, ready=${renderQa.health_ready?.status ?? 'skipped'}, sha=${renderQa.deployed_sha ?? 'unknown'})`,
        '',
        '## Commands',
        ...evidence.commands.map((c) => `- \`${c.label}\`: exit=${c.exit_code} (${c.duration_ms}ms) — \`${c.command}\``)
    ];
    writeFileSync(join(outDir, 'summary.md'), `${summaryLines.join('\n')}\n`, 'utf8');

    console.log(`Evidence written to ${evidencePath}`);
    if (!evidence.all_commands_ok) {
        process.exitCode = 1;
    }
    return { evidence, evidencePath };
}

if (process.argv[1] && resolve(process.argv[1]) === resolve(fileURLToPath(import.meta.url))) {
    await runEvidencePipeline(process.argv.slice(2));
}
