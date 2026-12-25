import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';

export function checkSkills() {
    const base = '.agents/skills';
    const guide = 'docs/agent-guide/README.md';
    const index = readFileSync(guide, 'utf8');
    const sharedInstructions = readFileSync('AGENTS.md', 'utf8');
    for (const skill of ['lucky5-engineering-workflow', 'lucky5-release-evidence']) {
        const skillReference = '.agents/skills/' + skill + '/SKILL.md';
        if (!sharedInstructions.includes(skillReference)) {
            throw new Error('AGENTS.md must route agents to ' + skillReference);
        }
    }
    const documents = ['README.md', 'AGENTS.md', 'CLAUDE.md', 'GEMINI.md', '.github/copilot-instructions.md',
        'docs/ONLINE_GAME_IMPLEMENTATION_PLAN.md', guide, 'docs/agent-guide/sources.md'];
    const skills = readdirSync(base, { withFileTypes: true }).filter(entry => entry.isDirectory());
    for (const { name } of skills) {
        const path = join(base, name, 'SKILL.md');
        const content = readFileSync(path, 'utf8').replaceAll('\r\n', '\n');
        const header = /^---\n([\s\S]*?)\n---\n/.exec(content)?.[1] ?? '';
        if (!/^[a-z0-9]+(?:-[a-z0-9]+)*$/.test(name) || !header.split('\n').includes('name: ' + name)
            || !/^description: (?:[^>\s].+|>\n +\S)/m.test(header)) {
            throw new Error('Invalid skill name or description in ' + path);
        }
        if (!index.includes('/' + name + '/SKILL.md)')) throw new Error('Missing skill index entry for ' + name);
        documents.push(path);
    }
    for (const path of documents) {
        const content = readFileSync(path, 'utf8');
        for (const match of content.matchAll(/\[[^\]\n]*\]\(([^)\s]+)\)/g)) {
            const link = match[1].split('#')[0];
            if (link && !/^(https?:|mailto:)/i.test(link) && !existsSync(resolve(dirname(path), link))) {
                throw new Error(path + ' points to missing file ' + link);
            }
        }
    }
    console.log('Validated', skills.length, 'indexed skills and local links in', documents.length, 'documents.');
}
