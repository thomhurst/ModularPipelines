import { mkdir, readdir, readFile, stat, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';

const maxReportBytes = 8 * 1024 * 1024;

export async function collectPowerShellCrashReports({
  directories, output, pids, startedAt, wait = () => delay(1000),
}) {
  const remaining = new Set(pids);
  // Allow for timestamps rounded to the start of the second.
  const earliestLaunch = Math.floor(startedAt / 1000) * 1000;
  // ReportCrash can finish writing after the child has exited.
  for (let scan = 0; remaining.size > 0 && scan < 6; scan++) {
    if (scan > 0) await wait();
    for (const directory of directories) {
      let entries;
      try {
        entries = await readdir(directory, { withFileTypes: true });
      } catch (error) {
        if (['ENOENT', 'EACCES', 'EPERM'].includes(error.code)) continue;
        throw error;
      }
      for (const entry of entries) {
        if (!entry.isFile() || !/^pwsh(?:[-_].*)?\.ips$/i.test(entry.name)) continue;
        const reportPath = path.join(directory, entry.name);
        let contents;
        let report;
        try {
          const { size, mtimeMs } = await stat(reportPath);
          if (mtimeMs < earliestLaunch || size > maxReportBytes) continue;
          contents = await readFile(reportPath, 'utf8');
          // Apple crash reports put metadata on line one and the report JSON after it.
          const newline = contents.indexOf('\n');
          if (newline < 0 || JSON.parse(contents.slice(0, newline))?.bug_type !== '309') continue;
          report = JSON.parse(contents.slice(newline + 1));
        } catch (error) {
          // A partial report can become readable on the next scan.
          if (error instanceof SyntaxError || ['ENOENT', 'EACCES', 'EPERM'].includes(error.code)) continue;
          throw error;
        }
        if (report?.procName !== 'pwsh' || report.parentPid !== process.pid || !remaining.has(report.pid)) continue;
        if (!(Date.parse(report.procLaunch) >= earliestLaunch)) continue;

        await mkdir(output, { recursive: true });
        await writeFile(path.join(output, `${report.pid}-${entry.name}`), contents);
        remaining.delete(report.pid);
        if (remaining.size === 0) return pids.size;
      }
    }
  }
  return pids.size - remaining.size;
}
