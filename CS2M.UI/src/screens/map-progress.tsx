import {bindValue, useValue} from "cs2/api";
import {LocalizedNumber, LocalizedString, Unit} from "cs2/l10n";
import type {ModuleRegistryExtend} from "cs2/modding";
import mod from "../../mod.json";
import {playerStatus} from "./join-game-menu";
import styles from "./map-progress.module.scss";

export const resyncWaitBinding = bindValue<number>(mod.id, "ResyncWaitSeconds", 0);
const downloadStage = bindValue<string>(mod.id, "DownloadStage", "");
const downloadDone = bindValue<number>(mod.id, "DownloadDone", 0);
const downloadRemaining = bindValue<number>(mod.id, "DownloadRemaining", 0);
const downloadSpeed = bindValue<number>(mod.id, "DownloadSpeed", 0);
const downloadTransport = bindValue<string>(mod.id, "DownloadTransport", "");
const repairDone = bindValue<number>(mod.id, "RepairDone", 0);
const repairTotal = bindValue<number>(mod.id, "RepairTotal", 0);

const duration = (seconds: number) => Math.floor(seconds / 60) + ":" + String(seconds % 60).padStart(2, "0");
const mib = (bytes: number) => <LocalizedNumber value={bytes / 1048576} unit={Unit.FloatSingleFraction} signed={false}/>;

function MapProgress() {
    const status = useValue(playerStatus);
    const wait = useValue(resyncWaitBinding);
    const stage = useValue(downloadStage);
    const done = useValue(downloadDone);
    const remaining = useValue(downloadRemaining);
    const speed = useValue(downloadSpeed);
    const transport = useValue(downloadTransport);
    const checked = useValue(repairDone);
    const targets = useValue(repairTotal);
    const total = done + remaining;
    const downloading = status === "DOWNLOADING_MAP" && stage === "" && total > 0;
    const repairing = status === "PLAYING" && stage === "repair" && targets > 0 && checked <= targets;
    let title: string;
    switch (status) {
        case "PLAYING":
            if (!(wait > 0)) return null;
            title = stage === "repair" || stage === "fallback" || stage === "verified" ?
                "CS2M.UI.Transfer." + stage : "CS2M.UI.Transfer.prepare";
            break;
        case "GET_SERVER_INFO":
        case "DIRECT_CONNECT":
        case "LOADING_MAP":
            title = `CS2M.UI.JoinStatus[${status}]`;
            break;
        case "CONNECTION_ESTABLISHED":
        case "WAITING_TO_JOIN":
            title = "CS2M.UI.Resync.Waiting";
            break;
        case "DOWNLOADING_MAP":
            title = downloading ? "CS2M.UI.JoinStatus[DOWNLOADING_MAP]" :
                stage === "cache" ? "CS2M.UI.Transfer.cache" : "CS2M.UI.Transfer.prepare";
            break;
        default:
            return null;
    }

    const progress = downloading ? 100 * done / total : repairing ? 100 * checked / targets : null;
    return (
        <div className={styles.layer}>
            <div className={styles.panel} role="status">
                <div className={styles.row}>
                    <span><LocalizedString id={title}/></span>
                    {repairing && <span>{`${checked} / ${targets}`}</span>}
                    {progress !== null && <span className={styles.percent}>{`${Math.floor(progress)}%`}</span>}
                </div>
                {progress === null && stage !== "verified" && stage !== "fallback" &&
                    <div className={styles.track}><div className={styles.waiting}/></div>}
                {progress !== null &&
                    <div className={styles.track} role="progressbar" aria-valuenow={Math.floor(progress)}>
                        <div className={styles.fill} style={{width: `${progress}%`}}/>
                    </div>}
                {downloading &&
                    <div className={styles.row}>
                        <span>{mib(done)} / {mib(total)} MiB</span>
                        {transport && <span>{transport}</span>}
                        {speed > 0 && <span>{mib(speed)} MiB/s</span>}
                        {speed > 0 && remaining > 0 && <span>{`≈ ${duration(Math.ceil(remaining / speed))}`}</span>}
                    </div>}
            </div>
        </div>
    );
}

// OverlayUI stays mounted when the game replaces the menu or city with its loading screen.
export const MapProgressOverlay: ModuleRegistryExtend = Component => props => (
    <>
        <Component {...props}/>
        <MapProgress/>
    </>
);
