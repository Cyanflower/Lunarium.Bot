import { ChannelType, PermissionsBitField } from 'discord.js';

const P = PermissionsBitField.Flags;

const CHANNEL_TYPE_NAMES = {
  [ChannelType.GuildText]: 'text',
  [ChannelType.GuildVoice]: 'voice',
  [ChannelType.GuildCategory]: 'category',
  [ChannelType.GuildAnnouncement]: 'announcement',
  [ChannelType.AnnouncementThread]: 'announcement-thread',
  [ChannelType.PublicThread]: 'public-thread',
  [ChannelType.PrivateThread]: 'private-thread',
  [ChannelType.GuildStageVoice]: 'stage',
  [ChannelType.GuildDirectory]: 'directory',
  [ChannelType.GuildForum]: 'forum',
  [ChannelType.GuildMedia]: 'media',
};

const THREAD_TYPES = new Set([
  ChannelType.AnnouncementThread,
  ChannelType.PublicThread,
  ChannelType.PrivateThread,
]);

const KEY_PERMISSIONS = [
  'Administrator',
  'ManageGuild',
  'ManageChannels',
  'ManageRoles',
  'ManageMessages',
  'ManageThreads',
  'KickMembers',
  'BanMembers',
  'ManageNicknames',
  'ManageWebhooks',
  'ManageEmojisAndStickers',
  'MentionEveryone',
  'ManageEvents',
  'ModerateMembers',
  'ViewAuditLog',
];

export function channelTypeName(type) {
  return CHANNEL_TYPE_NAMES[type] ?? `type-${type}`;
}

export function isThreadType(type) {
  return THREAD_TYPES.has(type);
}

/** Sanitize text for a single markdown line and optionally truncate it. */
export function clean(value, max = 160) {
  let text = String(value ?? '')
    .replace(/[\r\n]+/g, ' ')
    .trim();
  if (text.length > max) text = `${text.slice(0, max - 1)}…`;
  return text;
}

/** Markdown inline code that survives names containing backticks. */
export function inline(value) {
  const text = clean(value, 200);
  const ticks = text.includes('`') ? '``' : '`';
  const pad = text.startsWith('`') || text.endsWith('`') ? ' ' : '';
  return `${ticks}${pad}${text}${pad}${ticks}`;
}

/** A quoted, escaped value for fields such as topic. */
export function quote(value, max = 200) {
  return JSON.stringify(clean(value, max));
}

export function byPosition(a, b) {
  return (a.position ?? 0) - (b.position ?? 0) || a.id.localeCompare(b.id);
}

/**
 * What the bot can actually do in a channel, in a compact form.
 * `post` means "can create a forum/media post", not SendMessages.
 */
export function channelCapabilities(channel, me) {
  const permissions = channel.permissionsFor(me);
  if (!permissions) return [];

  const capabilities = [];
  if (permissions.has(P.ViewChannel)) capabilities.push('read');

  switch (channel.type) {
    case ChannelType.GuildText:
    case ChannelType.GuildAnnouncement:
      if (permissions.has(P.SendMessages)) capabilities.push('send');
      break;
    case ChannelType.GuildForum:
    case ChannelType.GuildMedia:
      if (permissions.has(P.CreatePublicThreads)) capabilities.push('post');
      break;
    case ChannelType.PublicThread:
    case ChannelType.PrivateThread:
    case ChannelType.AnnouncementThread:
      if (permissions.has(P.SendMessagesInThreads)) capabilities.push('send');
      break;
    case ChannelType.GuildVoice:
    case ChannelType.GuildStageVoice:
      if (permissions.has(P.Connect)) capabilities.push('connect');
      if (permissions.has(P.Speak)) capabilities.push('speak');
      break;
    default:
      break;
  }

  return capabilities;
}

export function keyPermissions(permissions) {
  const present = new Set(permissions.toArray());
  return KEY_PERMISSIONS.filter((name) => present.has(name));
}

export function roleFlags(role) {
  const flags = [];
  if (role.id === role.guild.id) flags.push('@everyone');
  if (role.managed) flags.push('managed');
  if (role.hoist) flags.push('hoist');
  if (role.mentionable) flags.push('mentionable');
  return flags;
}

export function formatTags(tags) {
  if (!tags || tags.length === 0) return [];
  return tags.map((tag) => `${clean(tag.name, 40)}:${tag.id}`);
}

export function formatEmoji(emoji) {
  if (!emoji) return null;
  const name = emoji.name ?? 'emoji';
  return emoji.id ? `${name}:${emoji.id}` : name;
}

export function iso(value) {
  if (!value) return null;
  const date = value instanceof Date ? value : new Date(value);
  return Number.isNaN(date.getTime()) ? null : date.toISOString();
}
