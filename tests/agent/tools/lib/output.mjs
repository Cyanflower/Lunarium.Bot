import { mkdir, rename, unlink, writeFile } from 'node:fs/promises';
import { dirname } from 'node:path';

/**
 * Write via a temp file + rename so a concurrent reader never sees a
 * half-written file. The temp file lives next to the target so rename
 * stays on the same filesystem.
 */
export async function writeAtomic(filePath, content) {
  await mkdir(dirname(filePath), { recursive: true });

  const tempPath = `${filePath}.tmp-${process.pid}-${Date.now()}`;
  try {
    await writeFile(tempPath, content, 'utf8');
    await rename(tempPath, filePath);
  } catch (error) {
    await unlink(tempPath).catch(() => {});
    throw error;
  }
}
