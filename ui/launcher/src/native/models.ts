import type { Preferences } from '../domain/types';

export interface NativeModDependency {
  name: string;
  title: string;
  requiredVersion: string;
  installedVersion: string;
  optional: boolean;
  status: 'missing' | 'outdated' | 'disabled' | 'enabled';
}

export interface NativeMod {
  id: string;
  title: string;
  version: string;
  loaderVersion: string;
  author: string;
  description: string;
  deps: string[];
  dependencies?: NativeModDependency[];
  side: number;
  size: number;
  enabled: boolean;
  error?: string;
  builtin?: boolean;
  changed?: number;
}
export interface NativePack {
  name: string;
  mods: string[];
}
export interface NativePatch {
  builtin?: boolean;
  required?: boolean;
  version?: string;
  id: string;
  name: string;
  description: string;
  targetVersion: string;
  launchArguments: string[];
  enabled: boolean;
}
export interface NativePreferences extends Partial<Preferences> {
  controlTextureSource?: 'drawn' | 'pe';
  autoBackup?: boolean;
  wifiOnly?: boolean;
  launchArguments?: string[];
  rendererPlugin?: string;
  cpuScheduling?: 'system' | 'performance';
  renderResolutionPercent?: number;
  fixed1080p?: boolean;
  highRefreshRate?: boolean;
  vulkanDiagnostics?: boolean;
  glesDiscardTargets?: boolean;
  textureMemorySaving?: boolean;
  textureOriginalsOnDisk?: boolean;
  managedMemoryMode?: 'default' | 'balanced' | 'aggressive';
  managedHeapLimitMiB?: number;
  discordPresence?: boolean;
}
export interface NativeSystemMemory {
  totalMiB: number;
  availableMiB: number;
  usedMiB: number;
  defaultLimitMiB?: number;
  maxLimitMiB?: number;
}
export interface NativeRenderer {
  identity: string;
  packageName: string;
  packageVersion: string;
  rendererId: string;
  displayName: string;
  description: string;
  backend: string;
}
export interface NativeInstalledVersion {
  id: string;
  version: string;
  active: boolean;
  available: boolean;
}
export type TerrariaSource = 'steam' | 'gog' | 'android';
export interface NativeInstalledTerraria {
  source: TerrariaSource;
  version: string;
  active: boolean;
  hasPeTextures: boolean;
}
export type IosTerrariaResourceKind = 'desktop' | 'mobile';
export interface IosTerrariaResources {
  desktopPresent: boolean;
  desktopPath: string;
  desktopContentDetected: boolean;
  desktopContentPath: string | null;
  desktopExecutablePresent: boolean;
  desktopExecutablePath: string | null;
  desktopSource: string | null;
  mobilePresent: boolean;
  mobilePath: string;
}
export interface NativeInstance {
  id: string;
  name: string;
  active: boolean;
  archived?: boolean;
  deleting?: boolean;
  versionId?: string;
}
export interface NativeSnapshot {
  protocol: 1;
  systemLocale?: string;
  releaseSource?: 'GitHub' | 'Gitee';
  busy: boolean;
  launchBlocked?: boolean;
  launchMessage?: string;
  message: string;
  progress: number;
  error: string | null;
  retry: boolean;
  operation: string;
  downloadCanPause?: boolean;
  launchStage?: 'resources' | 'ownership' | 'controls' | 'handoff' | null;
  ready: boolean;
  peContentMismatch?: boolean;
  storageGranted?: boolean;
  runtime: boolean;
  terraria: string | null;
  packageRevision?: number;
  terrariaSource?: TerrariaSource | null;
  installedTerraria?: NativeInstalledTerraria[];
  tml: string | null;
  tmlVersionIssue?: string | null;
  qualificationTmlTag?: string;
  qualificationTerrariaVersion?: string;
  mobileSoundEffects?: number;
  mobileImages?: number;
  mobileArtworkPrepared?: boolean;
  mobileUnresolvedImages?: number;
  mobileMusicChecked?: boolean;
  mobileMusicTracks?: number;
  mobileMissingMusicTracks?: number;
  mobileContentPrepared?: boolean;
  mobileContentChecked?: boolean;
  iosResources?: IosTerrariaResources;
  installedVersions?: NativeInstalledVersion[];
  instances?: NativeInstance[];
  activeInstance?: string;
  mods: NativeMod[];
  packs: NativePack[];
  patches: NativePatch[];
  renderers?: NativeRenderer[];
  preferences: NativePreferences;
  systemMemory?: NativeSystemMemory;
  appVersion: string;
  discordPresenceAvailable?: boolean;
}
export interface NativeRelease {
  id: string;
  tag: string;
  name: string;
  preview: boolean;
  size: number;
  qualificationBaseline?: boolean;
  terrariaVersion?: string;
}
export interface ReleasePage {
  source: 'gitee' | 'github';
  pinnedOnly: boolean;
  releases: NativeRelease[];
  hasMore: boolean;
}
