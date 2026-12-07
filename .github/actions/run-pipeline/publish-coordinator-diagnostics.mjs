import { open, readFile, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { DefaultArtifactClient } from '@actions/artifact';

const memoryFields = ['MemTotal', 'MemAvailable', 'SwapTotal', 'SwapFree'];

export async function snapshot(directory, meminfo = '/proc/meminfo') {
  const memoryKiB = {};
  const memory = await readFile(meminfo, 'utf8');
  for (const field of memoryFields) {
    const match = memory.match(new RegExp(`^${field}:\\s+(\\d+) kB$`, 'm'));
    if (match) memoryKiB[field] = Number(match[1]);
  }

  let progress = null;
  const file = await open(path.join(directory, 'progress'), 'r').catch(error => {
    if (error.code !== 'ENOENT') throw error;
    return null;
  });
  if (file) {
    try {
      // Read only the bounded, numeric record emitted by the pipeline host.
      const buffer = Buffer.alloc(64);
      const { bytesRead } = await file.read(buffer);
      const match = bytesRead < buffer.length && /^(\d{1,10}) (\d{1,10})$/.exec(buffer.toString('utf8', 0, bytesRead));
      if (match) progress = { started: Number(match[1]), ended: Number(match[2]) };
    } finally {
      await file.close();
    }
  }

  return { sampledAt: new Date().toISOString(), memoryKiB, progress };
}

export async function publishSnapshot(client, directory, name) {
  const diagnostics = path.join(directory, 'coordinator.json');
  await writeFile(diagnostics, JSON.stringify(await snapshot(directory)) + '\n');
  const result = await client.uploadArtifact(name, [diagnostics], directory, {
    retentionDays: 1,
    compressionLevel: 0,
  });
  return Boolean(result.id);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    if (!await publishSnapshot(new DefaultArtifactClient(), ...process.argv.slice(2))) process.exitCode = 1;
  } catch {
    process.exitCode = 1;
  }
}
