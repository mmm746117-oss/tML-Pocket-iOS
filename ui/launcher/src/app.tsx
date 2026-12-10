import { LensStage } from './components/lens-stage';
import { WallpaperVideo } from './components/wallpaper-video';
import { useTranslation } from './i18n';
import { useLayoutEffect, useRef } from 'react';
import {
  BottomNavigation,
  BottomNavigationHighlight,
  BottomNavigationHighlightItem,
  BottomNavigationItem,
  BottomNavigationLabel,
} from '@animate-ui/react/primitives/bottom-navigation';
import { motion } from 'motion/react';
import { Button, Icon, IconButton } from './components/ui';
import { OverlayHost } from './components/overlay-host';
import { DemoControl } from './components/demo-control';
import { PageTransition } from './components/page-transition';
import { HomePage } from './features/home';
import { GamesPage } from './features/games';
import { ModsPage } from './features/mods';
import { PatchesPage } from './features/patches';
import { SettingsPage } from './features/settings';
import { useGameActions } from './features/game-actions';
import {
  isResourceWorkspace,
  pageNames,
  profileTitle,
  resourceDestinations,
  useLauncher,
  workspaceNames,
} from './state/launcher';
import type { Page } from './domain/types';
import { NativeHomePage } from './features/native/pages';
import { IosHomePage } from './features/native/ios-home';
import { iosMode } from './native/bridge';
import { NativeGamesPage } from './features/native/games';
import { ControlPackLibrary } from './features/native/control-pack-library';
import { NativeModsPage } from './features/native/mods';
import { SteamLoginPage } from './features/native/steam/login';
import { SteamLibraryPage } from './features/native/steam/library';
import { NativeDownloadsPage } from './features/native/steam/downloads';
import { useDownloads } from './features/native/download-state';
import { useLaunchTransition } from './features/launch/transition';
import { NativeReleaseCatalog } from './features/native/release-catalog';
import { CrashReportHost } from './features/native/crash-report';
import { NativeWorkshopCatalog } from './features/native/workshop';
import { NativePacks } from './features/native/packs';

const destinations: { id: Page; symbol: string }[] = [
  { id: 'home', symbol: 'home' },
  { id: 'games', symbol: 'game' },
  { id: 'mods', symbol: 'mod' },
  { id: 'patches', symbol: 'patch' },
  { id: 'settings', symbol: 'settings' },
];
const help: Record<Page, string> = {
  home: '添加 Terraria 资源和 tModLoader，检查运行环境后选择配置启动。支持导入 Steam ZIP 和 GOG Linux .sh；Steam 下载完成后可离线启动，导入 Steam ZIP 需在启动时验证所有权。',
  games:
    '管理 Terraria 资源、tModLoader 版本和商店账户。已安装配置从底部版本选择器打开；下载新版本与本地导入在这里进行。',
  mods: '已安装模组支持搜索、启停、依赖联动、删除和批量操作。下载模组支持浏览、筛选、更新及连同依赖下载；模组包保存启用清单。管理时只读取文件元信息，无需加载模组。在线目录与下载在此原型中为示例。',
  patches:
    '内置适配随启动器提供，属于必需的运行环境，无法关闭。可选补丁按游戏版本管理，导入后校验依赖和兼容性。',
  settings: '更改启动器外观主题、界面UI、自定义背景、运行选项、触控和存储。',
};
export function App() {
  const { t } = useTranslation();
  const { state, toast, motionEnabled, nativeWorkspace } = useLauncher();
  return (
    <>
      <div
        data-view={nativeWorkspace || state.page}
        className={`app-shell ${state.preferences.background === 'video' ? 'has-video-wallpaper' : ''} ${nativeWorkspace ? 'has-native-workspace' : ''} ${isResourceWorkspace(nativeWorkspace) ? 'resource-workspace' : ''}`}
      >
        {state.preferences.background === 'video' && <WallpaperVideo />}
        {state.preferences.themeStyle === 'liquid' && state.preferences.background !== 'video' && <LensStage prefs={state.preferences} />}
        <Navigation />
        <main className={`main ${nativeWorkspace ? 'native-workspace' : ''}`}>
          <Header />
          <PageContent />
        </main>
        {state.page === 'home' && !nativeWorkspace && !iosMode && <LaunchDock />}
      </div>
      <div id="overlay-root">
        <CrashReportHost />
        <OverlayHost />
      </div>
      <motion.div
        id="toast"
        className={`toast ${toast ? 'show' : ''}`}
        role="status"
        aria-live="polite"
        initial={false}
        animate={{ opacity: toast ? 1 : 0, y: toast ? 0 : 8 }}
        transition={{ duration: motionEnabled ? 0.18 : 0 }}
      >
        {t(toast)}
      </motion.div>
    </>
  );
}
function Navigation() {
  const { t } = useTranslation();
  const { state, navigate, tasks, nativeMode, nativeState, nativeWorkspace, openWorkspace } =
    useGameActions();
  const resource = isResourceWorkspace(nativeWorkspace);
  const { motionEnabled } = useLauncher();
  const activeItem = resource || nativeWorkspace === 'control-packs' ? nativeWorkspace : state.page;
  const items = resource
    ? resourceDestinations.map((item) => ({ ...item, open: () => openWorkspace(item.id) }))
    : destinations.map((item) =>
        nativeMode && item.id === 'patches'
          ? { id: 'control-packs', symbol: 'sliders', label: '控制', open: () => openWorkspace('control-packs') }
          : { ...item, label: pageNames[item.id], open: () => navigate(item.id) },
      );
  const rail = useRef<HTMLElement>(null);
  const press = useRef<Animation | null>(null);
  const releaseLens = () => {
    const lens = rail.current?.querySelector<HTMLElement>('.nav-lens');
    if (!lens || !press.current) return;
    const scale = getComputedStyle(lens).scale;
    press.current.cancel();
    press.current = lens.animate([{ scale: scale === 'none' ? '1' : scale }, { scale: '1' }], {
      duration: 190, easing: 'cubic-bezier(.18,.8,.24,1)',
    });
    const current = press.current;
    current.onfinish = () => { if (press.current === current) press.current = null; };
  };
  useLayoutEffect(() => {
    const cancel = () => { press.current?.cancel(); press.current = null; };
    window.addEventListener('pointerup', releaseLens);
    window.addEventListener('pointercancel', cancel);
    window.addEventListener('blur', cancel);
    return () => {
      cancel();
      window.removeEventListener('pointerup', releaseLens);
      window.removeEventListener('pointercancel', cancel);
      window.removeEventListener('blur', cancel);
    };
  }, [motionEnabled, state.preferences.themeStyle]);
  return (
    <aside className="sidebar" ref={rail} onPointerDown={(event) => {
      if (!event.isPrimary || event.button !== 0 || !motionEnabled || state.preferences.themeStyle !== 'liquid'
          || !(event.target instanceof Element) || !event.target.closest('.nav-item')) return;
      const lens = rail.current?.querySelector<HTMLElement>('.nav-lens');
      if (!lens || !lens.animate) return;
      const from = getComputedStyle(lens).scale;
      press.current?.cancel();
      press.current = lens.animate([{ scale: from === 'none' ? '1' : from }, { scale: '.965 1.045' }], {
        duration: 90, easing: 'ease-out', fill: 'forwards',
      });
    }}>
      <a
        className="brand"
        href="#home"
        aria-label={t('tML Pocket Launcher 首页')}
        onClick={(event) => {
          event.preventDefault();
          navigate('home');
        }}
      >
        <img src="/pocket-launcher.png" alt="" width="38" height="38" />
      </a>
      <BottomNavigation
        value={activeItem}
        onValueChange={(id) => items.find((item) => item.id === id)?.open()}
        className="launcher-navigation"
        aria-label={resource ? t('下载分类') : t('主导航')}
      >
        <div className="nav-highlight-container">
          <BottomNavigationHighlight
            mode="parent"
            hover={false}
            transition={!motionEnabled ? { duration: 0 } : state.preferences.themeStyle === 'liquid'
              ? { type: 'spring', stiffness: 510, damping: 41, mass: .85 }
              : { type: 'tween', duration: .24, ease: [.22, .72, .25, 1] }}
            className="nav-lens animate-nav-lens"
          >
            <ul className="main-nav">
              {items.map(({ id, symbol, label }) => (
                <li key={id}>
                  <BottomNavigationHighlightItem value={id} asChild>
                    <BottomNavigationItem value={id} asChild>
                      <button
                        type="button"
                        className={`nav-item ${activeItem === id ? 'active' : ''}`}
                        data-page={resource ? undefined : id}
                        data-resource-page={resource ? id : undefined}
                      >
                        <Icon name={symbol} />
                        <BottomNavigationLabel show="always" className="navigation-label">
                          {t(label)}
                        </BottomNavigationLabel>
                      </button>
                    </BottomNavigationItem>
                  </BottomNavigationHighlightItem>
                </li>
              ))}
            </ul>
          </BottomNavigationHighlight>
        </div>
      </BottomNavigation>
      <div className="sidebar-bottom">
        <Button className="sidebar-task" data-action="tasks" onClick={tasks}>
          <Icon name="download" />
          <span>
            <strong>{t('下载与任务')}</strong>
            <small id="task-summary">
              {nativeMode
                ? nativeState?.busy
                  ? t(nativeState.message)
                  : t('没有正在进行的任务')
                : state.task
                  ? state.task.paused
                    ? t('1 项任务已暂停')
                    : t('1 项下载任务（示例）')
                  : t('没有正在进行的任务')}
            </small>
          </span>
          <span className="tiny-dot" />
        </Button>
        <div className="sidebar-foot">
          <span className="online-dot" /> {t('本地工作空间')} <span>v0.1</span>
        </div>
      </div>
    </aside>
  );
}
function Header() {
  const { t } = useTranslation();
  const {
    state,
    notice,
    openDialog,
    closeDialog,
    tasks,
    importInfo,
    addMods,
    getTerraria,
    navigate,
    update,
    nativeMode,
    nativeState,
    nativeWorkspace,
    closeWorkspace,
  } = useGameActions();
  const { activeCount, tasks: downloadTasks, clearRecords } = useDownloads();
  const downloadCount = nativeMode ? activeCount : Number(Boolean(state.task));
  const resource = isResourceWorkspace(nativeWorkspace);
  const pageTitle = t(nativeWorkspace ? workspaceNames[nativeWorkspace] : pageNames[state.page]);
  const helpTitle = t('{page}使用说明', { page: t(pageNames[state.page]) });
  const primary = nativeWorkspace
    ? null
    : state.page === 'games' && !nativeMode
      ? { label: '导入资源', action: 'get-terraria', run: getTerraria }
      : state.page === 'mods'
        ? nativeMode
          ? { label: '导入', action: 'import-mod', run: addMods }
          : { label: '导入游戏模组', action: 'import-mod', run: () => importInfo('mod') }
        : state.page === 'patches' || (nativeMode && state.page === 'settings' && state.settingsTab === 'patches')
          ? { label: '导入补丁', action: 'import-patch', run: () => importInfo('patch') }
          : null;
  return (
    <header className="topbar">
      {nativeWorkspace && nativeWorkspace !== 'control-packs' && (
        <Button className="workspace-back" aria-label={t('返回上一页')} onClick={closeWorkspace}>
          <Icon name="arrow" />
        </Button>
      )}
      {resource && (
        <IconButton symbol="house" label={t('返回首页')} onClick={() => navigate('home')} />
      )}
      <h1 className="screen-title" id="screen-title">
        {pageTitle}
      </h1>
      {!nativeWorkspace && state.page === 'home' && state.preferences.themeStyle === 'tml' && (
        <img
          className="tml-wordmark"
          src="/tml-pocket-wordmark.svg"
          alt=""
          width="181"
          height="28"
        />
      )}
      <div className="page-tabs" id="page-tabs" />
      {nativeWorkspace !== 'control-packs' && <div className="topbar-actions">
        <span id="screen-action">
          {primary && (
            <Button
              className="screen-primary"
              data-action={primary.action}
              aria-label={t(primary.label)}
              title={t(primary.label)}
              onClick={primary.run}
            >
              {nativeMode && state.page === 'mods' ? (
                <svg aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round">
                  <path d="M12 3v12m-5-5 5 5 5-5M4 16v4h16v-4" />
                </svg>
              ) : <Icon name="plus" />}
              <span>{t(primary.label)}</span>
            </Button>
          )}
        </span>
        {!nativeWorkspace && (
          <IconButton
            symbol="info"
            label={helpTitle}
            data-action="page-help"
            onClick={() =>
              notice(
                helpTitle,
                nativeMode
                  ? state.page === 'mods'
                    ? t(
                        '导入游戏模组，查看模组信息，管理启用清单与模组包。创意工坊部分文件需要 Steam 客户端获取后导入。',
                      )
                    : state.page === 'games'
                      ? t(
                          '从 Steam / GOG 下载已购 Terraria 资源，导入本地资源包，或选择官方 tModLoader 发行版本。',
                        )
                      : t(help[state.page])
                  : t(help[state.page]),
                <DemoControl />,
              )
            }
          />
        )}
        {((!nativeWorkspace && (!nativeMode || state.page !== 'games')) || resource) && (
          <Button
            className="icon-button portrait-account"
            aria-label={t(
              nativeMode && !resource ? '管理 Terraria 资源' : '管理 Steam 和 GOG 账户',
            )}
            data-action="accounts"
            onClick={() => {
              update((current) => ({
                ...current,
                gameTab: nativeMode
                  ? !resource && nativeState?.terrariaSource
                    ? 'installed'
                    : 'sources'
                  : 'accounts',
              }));
              navigate('games');
            }}
          >
            <Icon name={nativeMode && !resource ? 'game' : 'user'} />
          </Button>
        )}
        {nativeWorkspace === 'downloads' && (
          <Button disabled={!downloadTasks.some(task => task.status !== 'queued' && task.status !== 'running')}
            onClick={() => openDialog({
              title: t('删除所有记录'),
              description: t('清除已完成、失败、已取消和已暂停的记录？已安装文件会保留，正在下载和排队的任务会继续。'),
              actions: <><Button onClick={() => closeDialog()}>{t('取消')}</Button>
                <Button onClick={() => { clearRecords(); closeDialog(); }}>{t('删除所有记录')}</Button></>,
            })}>{t('删除所有记录')}</Button>
        )}
        <Button
          className={resource ? 'resource-download-action' : 'icon-button'}
          aria-label={t('打开下载任务')}
          data-action="tasks"
          onClick={tasks}
        >
          <Icon name="download" />
          {resource && <span>{t('下载')}</span>}
          <span id="task-badge" hidden={downloadCount === 0}>
            {downloadCount}
          </span>
        </Button>
        {resource && (
          <IconButton
            symbol="settings"
            label={t('打开设置')}
            onClick={() => navigate('settings')}
          />
        )}
      </div>}
    </header>
  );
}
function PageContent() {
  const { state, motionEnabled, nativeMode, nativeWorkspace } = useLauncher();
  const content = useRef<HTMLDivElement>(null);
  const scroller = useRef<HTMLDivElement>(null);
  const positions = useRef(new Map<string, number>());
  const key =
    nativeWorkspace ||
    [
      state.page,
      state.page === 'games'
        ? state.gameTab
        : state.page === 'mods'
          ? state.modTab
          : state.page === 'patches'
            ? state.patchTab
            : state.page === 'settings'
              ? state.settingsTab
              : '',
    ].join(':');
  const committed = useRef(key);
  const mounted = useRef(false);
  useLayoutEffect(() => {
    const element = scroller.current;
    if (!element) return;
    const changed = committed.current !== key;
    if (changed || !mounted.current) element.scrollTop = positions.current.get(key) || 0;
    if (changed && (nativeWorkspace || committed.current.split(':')[0] !== state.page))
      content.current?.focus({ preventScroll: true });
    committed.current = key;
    mounted.current = true;
  }, [key, motionEnabled, state.page, nativeWorkspace]);
  const pages: Record<Page, React.ReactNode> = {
    home: iosMode ? <IosHomePage /> : nativeMode ? <NativeHomePage /> : <HomePage />,
    games: nativeMode ? <NativeGamesPage /> : <GamesPage />,
    mods: nativeMode ? <NativeModsPage /> : <ModsPage />,
    patches: <PatchesPage />,
    settings: <SettingsPage />,
  };
  return (
    <div
      className="page-content"
      id="page-content"
      tabIndex={-1}
      aria-labelledby="screen-title"
      ref={content}
    >
      <div
        className="page-scroll"
        ref={scroller}
        onScroll={(event) =>
          positions.current.set(committed.current, event.currentTarget.scrollTop)
        }
      >
        <PageTransition
          pageKey={nativeWorkspace || state.page}
          effect="push"
          className="page-frame"
        >
          {nativeWorkspace === 'steam-login' ? (
            <SteamLoginPage />
          ) : nativeWorkspace === 'steam-library' ? (
            <SteamLibraryPage />
          ) : nativeWorkspace === 'downloads' ? (
            <NativeDownloadsPage />
          ) : nativeWorkspace === 'control-packs' ? (
            <ControlPackLibrary />
          ) : nativeWorkspace === 'resource-versions' ? (
            <NativeReleaseCatalog />
          ) : nativeWorkspace === 'resource-mods' ? (
            <NativeWorkshopCatalog appId={1281930} />
          ) : nativeWorkspace === 'resource-assets' ? (
            <NativeWorkshopCatalog appId={105600} />
          ) : nativeWorkspace === 'resource-packs' ? (
            <NativePacks catalog />
          ) : (
            pages[state.page]
          )}
        </PageTransition>
      </div>
    </div>
  );
}
function LaunchDock() {
  const { t } = useTranslation();
  const launchTransition = useLaunchTransition();
  const { state, navigate, update, instances, notice, showInfo, nativeMode, nativeState, openWorkspace } =
    useGameActions();
  const ready = nativeMode ? nativeState?.ready === true : state.demo;
  const activeInstance = nativeState?.instances?.find((instance) => instance.active);
  const instanceName =
    activeInstance?.id === 'default' && activeInstance.name === '默认实例'
      ? t('默认实例')
      : activeInstance?.name;
  const source = nativeState?.terrariaSource;
  const sourceName = source === 'android' ? 'Terraria PE' : source === 'gog' ? 'GOG' : 'Steam';
  const openGameSources = () => {
    update((current) => ({
      ...current,
      gameTab: nativeMode ? (source ? 'installed' : 'sources') : 'accounts',
    }));
    navigate('games');
  };
  return (
    <aside className="game-dock" aria-label={t('当前游戏与启动操作')}>
      <Button className="dock-account" data-action="accounts" onClick={openGameSources}>
        <span className="dock-avatar">
          {nativeMode ? (
            <img src="/terraria.png" alt="" width={26} height={26} />
          ) : (
            <Icon name="user" />
          )}
        </span>
        <span>
          <strong>{t(nativeMode ? 'Terraria 资源' : '未连接账户')}</strong>
          <small>
            {nativeMode
              ? source
                ? [sourceName, nativeState?.terraria].filter(Boolean).join(' · ')
                : t('添加游戏资源')
              : 'Steam / GOG'}
          </small>
        </span>
        <Icon name="chevron" />
      </Button>
      <footer className="launch-bar" id="launch-bar" aria-label={t('游戏启动控制')}>
        <Button
          className="instance-picker"
          data-action="instances"
          aria-label={t('选择游戏版本与配置')}
          title={state.demo ? t(profileTitle(state.profile)) : t('选择游戏版本与配置')}
          onClick={instances}
        >
          <span className="instance-icon">
            <img src="/tmodloader.png" alt="" />
          </span>
          <span>
            <small>
              {nativeMode
                ? nativeState?.tml || t('尚未安装')
                : state.demo
                  ? t('已安装 · 示例配置')
                  : t('尚未安装')}
            </small>
            <strong>
              {nativeMode
                ? instanceName || t('游戏实例')
                : state.demo
                  ? t(profileTitle(state.profile))
                  : t('选择版本')}
            </strong>
          </span>
          <Icon name="chevron" />
        </Button>
        <div className="launch-group">
          <button
            type="button"
            className="launch-button"
            disabled={
              launchTransition.active ||
              (nativeMode && (!nativeState || (nativeState.launchBlocked ?? nativeState.busy)))
            }
            data-action={ready ? 'launch' : 'prepare'}
            onClick={(event) => {
              if (nativeMode) {
                if (ready) launchTransition.start(event.currentTarget);
                else if (!nativeState?.tml) openWorkspace('resource-versions');
                else openGameSources();
              } else if (state.demo) {
                notice(
                  t('游戏启动流程'),
                  t('准备运行环境 → 应用兼容配置 → 加载游戏 → 显示游戏画面。'),
                  <div className="info-strip dialog-spaced">
                    {t('当前是框架原型；这里展示启动入口，未启动真实游戏。')}
                  </div>,
                );
              } else {
                navigate('games');
              }
            }}
          >
            <Icon name="play" />
            <span>{ready ? t('启动游戏') : t('准备游戏')}</span>
          </button>
        </div>
        <Button className="launch-utility" data-action="logs" onClick={() => showInfo('logs')}>
          <Icon name="file" />
          <span>{t('启动日志')}</span>
        </Button>
      </footer>
    </aside>
  );
}
