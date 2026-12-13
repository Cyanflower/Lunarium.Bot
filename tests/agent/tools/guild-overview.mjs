import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';
import {
  ChannelType,
  PermissionsBitField,
  version as discordJsVersion,
} from 'discord.js';

import { GUILD_DIR, loadEnv } from './lib/env.mjs';
import { withGuild } from './lib/discord.mjs';
import { writeAtomic } from './lib/output.mjs';
import {
  byPosition,
  channelCapabilities,
  channelTypeName,
  clean,
  formatEmoji,
  formatTags,
  inline,
  isThreadType,
  iso,
  keyPermissions,
  quote,
  roleFlags,
} from './lib/format.mjs';

const HELP = `Usage: node tools/guild-overview.mjs [options]

Write a markdown overview of the test guild (channels, roles, active threads).

Options:
  --guild <id>        Guild id (default: TEST_GUILD from .env)
  --out <path>        Output file (default: guild/guild.md)
  --stdout            Print markdown to stdout instead of writing a file
  --max-threads <n>   Active threads shown per channel (default: 5, 0 = none)
  -h, --help          Show this help

Notes:
  - Archived threads and forum posts are intentionally excluded.
  - memberCount is approximate (gateway value).
  - stdout only receives the markdown when --stdout is used; otherwise the
    script prints a one-line summary and the agent should read the file.
`;

function verificationLevelName(level) {
  return ['none', 'low', 'medium', 'high', 'very-high'][level] ?? String(level);
}

function premiumTierName(tier) {
  return ['none', 'tier-1', 'tier-2', 'tier-3'][tier] ?? String(tier);
}

function sortOrderName(value) {
  if (value == null) return null;
  return value === 1 ? 'creation-date' : 'latest-activity';
}

function forumLayoutName(value) {
  if (value == null || value === 0) return null;
  return ['not-set', 'list', 'gallery'][value] ?? String(value);
}

function renderThread(thread) {
  const parts = [
    `  - ${inline(thread.name)} id=${inline(thread.id)} ${channelTypeName(thread.type)}`,
    `created=${iso(thread.createdAt)}`,
    `msgCount=${thread.messageCount ?? 0}`,
  ];
  if (thread.locked) parts.push('locked');
  return parts.join(' ');
}

function renderThreads(threads, maxThreads) {
  if (!threads || threads.length === 0 || maxThreads === 0) return [];

  const shown = threads.slice(0, maxThreads);
  const lines = shown.map(renderThread);
  const remaining = threads.length - shown.length;
  if (remaining > 0) {
    lines.push(`  - ... +${remaining} more active thread(s)`);
  }
  return lines;
}

function renderChannel(channel, { me, threadsByParent, maxThreads }) {
  const parts = [
    `- ${inline(channel.name)} id=${inline(channel.id)}`,
    `type=${channelTypeName(channel.type)}`,
    `pos=${channel.position ?? '-'}`,
    `bot=[${channelCapabilities(channel, me).join(',')}]`,
  ];

  if (channel.topic) parts.push(`topic=${quote(channel.topic)}`);
  if (channel.nsfw) parts.push('nsfw=yes');
  if (channel.rateLimitPerUser) parts.push(`slow=${channel.rateLimitPerUser}s`);
  if (channel.defaultAutoArchiveDuration) {
    parts.push(`autoArchive=${channel.defaultAutoArchiveDuration}m`);
  }

  if (
    channel.type === ChannelType.GuildVoice ||
    channel.type === ChannelType.GuildStageVoice
  ) {
    if (channel.bitrate) parts.push(`bitrate=${Math.round(channel.bitrate / 1000)}kbps`);
    if (channel.userLimit) parts.push(`userLimit=${channel.userLimit}`);
    if (channel.rtcRegion) parts.push(`rtcRegion=${channel.rtcRegion}`);
  }

  if (
    channel.type === ChannelType.GuildForum ||
    channel.type === ChannelType.GuildMedia
  ) {
    const tags = formatTags(channel.availableTags);
    if (tags.length > 0) parts.push(`tags=[${tags.join(', ')}]`);

    const defaultReaction = formatEmoji(channel.defaultReactionEmoji);
    if (defaultReaction) parts.push(`defaultReaction=${defaultReaction}`);

    const sortOrder = sortOrderName(channel.defaultSortOrder);
    if (sortOrder) parts.push(`sort=${sortOrder}`);

    const layout = forumLayoutName(channel.defaultForumLayout);
    if (layout) parts.push(`layout=${layout}`);

    if (channel.defaultThreadRateLimitPerUser) {
      parts.push(`defaultThreadSlow=${channel.defaultThreadRateLimitPerUser}s`);
    }
  }

  const activeThreads = threadsByParent.get(channel.id);
  if (activeThreads?.length) parts.push(`activeThreads=${activeThreads.length}`);

  const lines = [parts.join(' ')];
  lines.push(...renderThreads(activeThreads, maxThreads));
  return lines;
}

export function buildMarkdown({ client, guild, me, activeThreads, threadWarning, maxThreads }) {
  const allChannels = [...guild.channels.cache.values()].filter(Boolean);
  const topLevel = allChannels.filter((channel) => !isThreadType(channel.type));
  const categories = topLevel
    .filter((channel) => channel.type === ChannelType.GuildCategory)
    .sort(byPosition);
  const categoryIds = new Set(categories.map((category) => category.id));
  const uncategorized = topLevel
    .filter(
      (channel) =>
        channel.type !== ChannelType.GuildCategory &&
        (!channel.parentId || !categoryIds.has(channel.parentId)),
    )
    .sort(byPosition);

  const childrenByCategory = new Map(categories.map((category) => [category.id, []]));
  for (const channel of topLevel) {
    if (channel.parentId && childrenByCategory.has(channel.parentId)) {
      childrenByCategory.get(channel.parentId).push(channel);
    }
  }
  for (const children of childrenByCategory.values()) children.sort(byPosition);

  const threadsByParent = new Map();
  for (const thread of activeThreads.values()) {
    if (!thread.parentId) continue;
    if (!threadsByParent.has(thread.parentId)) threadsByParent.set(thread.parentId, []);
    threadsByParent.get(thread.parentId).push(thread);
  }
  for (const threads of threadsByParent.values()) {
    threads.sort((a, b) => b.createdTimestamp - a.createdTimestamp);
  }

  const roles = [...guild.roles.cache.values()].sort(
    (a, b) => b.position - a.position || a.id.localeCompare(b.id),
  );

  const counts = {
    channels: topLevel.filter((channel) => channel.type !== ChannelType.GuildCategory)
      .length,
    categories: categories.length,
    roles: roles.length,
    activeThreads: activeThreads.size,
  };

  const lines = [
    `# Guild Overview: ${clean(guild.name, 100)}`,
    '',
    `> generated: ${new Date().toISOString()}`,
    `> guild: ${inline(guild.id)} | bot: ${inline(client.user.tag)} id=${inline(client.user.id)} | discord.js: ${discordJsVersion} | schema: 1`,
    '> scope: channels, roles, active threads only. Archived threads and forum posts are not included.',
    `> counts: ${counts.channels} channels, ${counts.categories} categories, ${counts.roles} roles, ${counts.activeThreads} active threads`,
  ];

  if (threadWarning) {
    lines.push(`> warning: active threads unavailable (${clean(threadWarning, 120)})`);
  }

  lines.push('', '## Guild', `- id: ${inline(guild.id)}`, `- name: ${inline(guild.name)}`);
  if (guild.description) lines.push(`- description: ${quote(guild.description, 300)}`);
  lines.push(
    `- ownerId: ${inline(guild.ownerId)}`,
    `- createdAt: ${iso(guild.createdAt)}`,
    `- memberCount: ~${guild.memberCount}`,
    `- verificationLevel: ${verificationLevelName(guild.verificationLevel)}`,
    `- premiumTier: ${premiumTierName(guild.premiumTier)}`,
    `- locale: ${guild.preferredLocale}`,
  );
  if (guild.premiumSubscriptionCount) {
    lines.push(`- boosts: ${guild.premiumSubscriptionCount}`);
  }
  if (guild.features?.length) {
    lines.push(`- features: [${guild.features.join(', ')}]`);
  }

  const isAdmin = me.permissions.has(PermissionsBitField.Flags.Administrator);
  const guildPerms = isAdmin
    ? 'Administrator (all)'
    : me.permissions.toArray().join(', ');

  lines.push(
    '',
    '## Bot',
    `- id: ${inline(me.id)}`,
    `- tag: ${inline(me.user.tag)}`,
    `- highestRole: ${inline(me.roles.highest.name)} id=${inline(me.roles.highest.id)} pos=${me.roles.highest.position}`,
    `- admin: ${isAdmin ? 'yes' : 'no'}`,
    `- guildPerms: [${guildPerms}]`,
  );

  lines.push('', '## Channels');
  if (topLevel.length === 0) {
    lines.push('- (none visible)');
  }

  if (uncategorized.length > 0) {
    lines.push('### Uncategorized');
    for (const channel of uncategorized) {
      lines.push(...renderChannel(channel, { me, threadsByParent, maxThreads }));
    }
  }

  for (const category of categories) {
    lines.push(
      `### Category ${inline(category.name)} id=${inline(category.id)} pos=${category.position ?? '-'}`,
    );
    const children = childrenByCategory.get(category.id) ?? [];
    if (children.length === 0) {
      lines.push('- (empty)');
      continue;
    }
    for (const channel of children) {
      lines.push(...renderChannel(channel, { me, threadsByParent, maxThreads }));
    }
  }

  lines.push('', '## Roles');
  if (roles.length === 0) {
    lines.push('- (none visible)');
  } else {
    for (const role of roles) {
      const flags = roleFlags(role);
      const permissions = keyPermissions(role.permissions);
      const color = role.color
        ? role.hexColor ??
          `#${role.color.toString(16).padStart(6, '0')}`
        : 'default';
      const parts = [
        `- ${inline(role.name)} id=${inline(role.id)}`,
        `pos=${role.position}`,
        `color=${color}`,
      ];
      if (flags.length > 0) parts.push(`flags=[${flags.join(',')}]`);
      if (permissions.length > 0) parts.push(`perms=[${permissions.join(',')}]`);
      lines.push(parts.join(' '));
    }
  }

  lines.push('');
  return { markdown: lines.join('\n'), counts };
}

async function main() {
  const { values } = parseArgs({
    options: {
      guild: { type: 'string' },
      out: { type: 'string' },
      stdout: { type: 'boolean', default: false },
      'max-threads': { type: 'string', default: '5' },
      help: { type: 'boolean', short: 'h', default: false },
    },
    allowPositionals: false,
  });

  if (values.help) {
    process.stdout.write(HELP);
    return;
  }

  const maxThreads = Number.parseInt(values['max-threads'], 10);
  if (!Number.isInteger(maxThreads) || maxThreads < 0) {
    throw new Error(`--max-threads must be a non-negative integer, got ${values['max-threads']}`);
  }

  loadEnv();

  await withGuild({ guildId: values.guild }, async ({ client, guild }) => {
    const [me] = await Promise.all([
      guild.members.fetch(client.user.id),
      guild.channels.fetch(),
      guild.roles.fetch(),
    ]);

    let activeThreads = new Map();
    let threadWarning = null;
    try {
      activeThreads = (await guild.channels.fetchActiveThreads()).threads;
    } catch (error) {
      threadWarning = error.message;
    }

    const { markdown, counts } = buildMarkdown({
      client,
      guild,
      me,
      activeThreads,
      threadWarning,
      maxThreads,
    });

    if (values.stdout) {
      process.stdout.write(markdown);
      return;
    }

    const outPath = values.out ?? join(GUILD_DIR, 'guild.md');
    await writeAtomic(outPath, markdown);
    process.stdout.write(
      `wrote ${outPath} (${counts.channels} channels, ${counts.roles} roles, ${counts.activeThreads} active threads)\n`,
    );
  });
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  main().catch((error) => {
    process.stderr.write(`error: ${error.message}\n`);
    process.exitCode = 1;
  });
}
