import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

/** tests/agent/ */
export const AGENT_ROOT = fileURLToPath(new URL('../../', import.meta.url));
export const ENV_PATH = join(AGENT_ROOT, '.env');
export const GUILD_DIR = join(AGENT_ROOT, 'guild');

/**
 * Load tests/agent/.env regardless of the current working directory.
 * Existing process environment variables take precedence over the file.
 */
export function loadEnv() {
  try {
    process.loadEnvFile(ENV_PATH);
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
  }
}

export function requireEnv(name) {
  const value = process.env[name];
  if (!value) {
    throw new Error(`missing env var ${name} (expected in ${ENV_PATH})`);
  }
  return value;
}

/** --guild wins over TEST_GUILD; null means "auto-detect". */
export function resolveGuildId(cliValue) {
  return cliValue || process.env.TEST_GUILD || null;
}
