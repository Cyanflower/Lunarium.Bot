import { Client, GatewayIntentBits } from 'discord.js';
import { requireEnv, resolveGuildId } from './env.mjs';

// Discord.js uses undici for REST and the `ws` package for the gateway.
// undici does not honor HTTP_PROXY on its own, and `ws` only honors it via
// the global http(s) agent, so configure both when a proxy is present.
const proxyUrl =
  process.env.HTTPS_PROXY || process.env.HTTP_PROXY || null;

let restAgent = null;
if (proxyUrl) {
  process.env.GLOBAL_AGENT_HTTPS_PROXY ??= proxyUrl;
  process.env.GLOBAL_AGENT_HTTP_PROXY ??= proxyUrl;

  try {
    await import('global-agent/bootstrap.js');
  } catch (error) {
    process.stderr.write(
      `warning: global-agent unavailable, WebSocket proxy may not work: ${error.message}\n`,
    );
  }

  const { ProxyAgent } = await import('undici');
  restAgent = new ProxyAgent(proxyUrl);
}

/**
 * Login, resolve the guild, run `fn`, and always destroy the client.
 *
 * Only the Guilds intent is requested here. Scripts that need message
 * content or member lists must opt into the additional intents themselves.
 */
export async function withGuild({ guildId } = {}, fn) {
  const token = requireEnv('AGENT_BOT_TOKEN');
  const client = new Client({
    intents: [GatewayIntentBits.Guilds],
    ...(restAgent ? { rest: { agent: restAgent } } : {}),
  });

  try {
    await client.login(token);

    const id = resolveGuildId(guildId);
    let guild;

    if (id) {
      guild = await client.guilds.fetch(id);
    } else {
      const guilds = await client.guilds.fetch();
      if (guilds.size === 0) {
        throw new Error('the bot is not in any guild');
      }
      if (guilds.size > 1) {
        const list = guilds
          .map((guild) => `${guild.id} (${guild.name})`)
          .join(', ');
        throw new Error(
          `TEST_GUILD is not set and the bot is in ${guilds.size} guilds: ${list}; pass --guild`,
        );
      }
      guild = await client.guilds.fetch(guilds.first().id);
    }

    return await fn({ client, guild });
  } finally {
    client.destroy();
  }
}
