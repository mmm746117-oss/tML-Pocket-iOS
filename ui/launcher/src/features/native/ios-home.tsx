import { Button } from '../../components/ui';
import { nativeRequest } from '../../native/bridge';
import { useLauncher } from '../../state/launcher';
import { useLaunchTransition } from '../launch/transition';
import './ios-home.css';

export function IosTerrariaImportButton({ className, pickNew = false }: { className?: string; pickNew?: boolean }) {
  const { nativeState, notify } = useLauncher();
  const launch = useLaunchTransition();
  const resume = !pickNew && !!nativeState?.mobileSoundEffects &&
    (!nativeState.mobileArtworkPrepared || !nativeState.mobileMusicChecked || !nativeState.mobileContentChecked);

  const start = async () => {
    try {
      const imported = resume
        ? await nativeRequest('terraria.mobile.artwork')
        : await nativeRequest('import.pick', { kind: 'terraria-mobile-ipa' });
      if (imported) notify('Terraria IPA preparation finished.');
    } catch (error) {
      notify(error instanceof Error ? error.message : 'Could not prepare the Terraria IPA.');
    }
  };

  return (
    <Button
      className={className}
      variant={className ? undefined : 'primary'}
      disabled={!nativeState || nativeState.busy || nativeState.launchBlocked || launch.active}
      symbol="folder"
      onClick={() => void start()}
    >
      {resume ? 'Resume IPA import' : 'Import IPA'}
    </Button>
  );
}

export function IosHomePage() {
  const { nativeState: status, navigate, openWorkspace } = useLauncher();
  const launch = useLaunchTransition();
  const needsRelease = !!status?.terraria && (!status.tml || !!status.tmlVersionIssue);
  const playEnabled = status?.ready === true && !(status.launchBlocked ?? status.busy) && !launch.active;
  const prepared = status?.mobileArtworkPrepared && status.mobileMusicChecked && status.mobileContentChecked;
  let message = 'Choose your Terraria Mobile 1.4.4.9 (Build 993) IPA.';
  if (!status) message = 'Checking game files…';
  else if (status.busy) message = status.message;
  else if (status.ready) message = `tModLoader ${status.tml}`;
  else if (needsRelease) message = status.tmlVersionIssue || 'Choose a compatible tModLoader release.';
  else if (status.mobileContentPrepared && prepared) message = 'Terraria game files are ready. Purchase verification is still required to play.';
  else if (prepared) {
    message = status.mobileMissingMusicTracks
      ? `${status.mobileMissingMusicTracks} required music tracks are missing. IPA-only play still needs complete game assets and ownership verification.`
      : 'Sounds, artwork, fonts, and music prepared. IPA-only play still needs complete game assets and ownership verification.';
  } else if (status.mobileSoundEffects) {
    message = 'The IPA is already saved. Resume to finish preparing its resources.';
  }

  return (
    <section className="panel ios-home" aria-labelledby="ios-home-title">
      <img src="/tmodloader.png" width="64" height="64" alt="" />
      <h2 id="ios-home-title">tModLoader</h2>
      <p role="status" id="ios-play-status">{message}</p>
      <div className="ios-home-actions">
        {!status?.terraria && !prepared && <IosTerrariaImportButton />}
        {needsRelease && (
          <Button variant="primary" disabled={status.busy} onClick={() => openWorkspace('resource-versions')}>
            Choose tModLoader
          </Button>
        )}
        <Button variant={playEnabled ? 'primary' : undefined} symbol="play" disabled={!playEnabled}
          aria-describedby="ios-play-status" onClick={(event) => launch.start(event.currentTarget)}>
          Play
        </Button>
      </div>
      <Button className="quiet-action" onClick={() => navigate('games')}>Manage games</Button>
    </section>
  );
}
