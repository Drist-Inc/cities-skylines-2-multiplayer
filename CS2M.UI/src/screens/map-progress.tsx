import {bindValue, trigger, useValue} from "cs2/api";
import {Button} from "cs2/ui";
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
const sessionLost = bindValue<boolean>(mod.id, "SessionLost", false);
const repairDone = bindValue<number>(mod.id, "RepairDone", 0);
const repairTotal = bindValue<number>(mod.id, "RepairTotal", 0);

const phases = ["Host", "Cache", "Network", "Map", "Simulation"] as const;
type Phase = typeof phases[number];
type TransferDetails = Record<Lowercase<Phase>, number> & {
    phase: Phase | "Idle" | "Summary";
    cachedBytes: number;
    payloadBytes: number;
    verifiedRate: number;
    editsDone: number;
    editsTotal: number;
};
const transferDetails = bindValue<TransferDetails | null>(mod.id, "TransferDetails", null);

const duration = (seconds: number) => Math.floor(seconds / 60) + ":" + String(seconds % 60).padStart(2, "0");
const mib = (bytes: number) => <LocalizedNumber value={bytes / 1048576} unit={Unit.FloatSingleFraction} signed={false}/>;

function Timings({details}: {details: TransferDetails}) {
    const active = details.phase === "Summary" ? phases.length : phases.findIndex(phase => phase === details.phase);
    return <div className={styles.timings}>
        {phases.slice(0, active + 1).map((phase, index) => {
            const ms = details[phase.toLowerCase() as Lowercase<Phase>];
            const bytes = phase === "Cache" && active > index ? details.cachedBytes :
                phase === "Network" ? details.payloadBytes : null;
            return <div className={styles.row} key={phase}>
                <span className={index === active ? styles.current : undefined}>
                    <LocalizedString id={"CS2M.UI.Transfer.time" + phase}/>
                </span>
                {bytes !== null && <span className={styles.bytes}>{mib(bytes)} MiB</span>}
                <span className={styles.elapsed}>
                    <LocalizedNumber value={ms / 1000} unit={Unit.FloatSingleFraction} signed={false}/>
                    {" "}<LocalizedString id="CS2M.UI.Transfer.seconds"/>
                </span>
            </div>;
        })}
    </div>;
}

function MapProgress() {
    const status = useValue(playerStatus);
    const disconnected = useValue(sessionLost);
    const wait = useValue(resyncWaitBinding);
    const stage = useValue(downloadStage);
    const done = useValue(downloadDone);
    const remaining = useValue(downloadRemaining);
    const speed = useValue(downloadSpeed);
    const transport = useValue(downloadTransport);
    const checked = useValue(repairDone);
    const targets = useValue(repairTotal);
    const details = useValue(transferDetails);
    const verifiedRate = details?.phase === "Network" ? details.verifiedRate : speed;
    const summary = status === "PLAYING" && !wait && details?.phase === "Summary";
    const starting = status === "PLAYING" && !wait && details?.phase === "Simulation";
    const applying = starting && details.editsTotal > 0 && details.editsDone < details.editsTotal;
    const showTimes = status !== "PLAYING" || starting || summary || (stage === "prepare" && details?.phase === "Host");
    const total = done + remaining;
    const downloading = status === "DOWNLOADING_MAP" && stage === "" && total > 0;
    const repairing = status === "PLAYING" && stage === "repair" && targets > 0 && checked <= targets;
    let title: string;
    switch (status) {
        case "INACTIVE":
            if (!disconnected) return null;
            return <div className={styles.layer}>
                <div className={styles.panel} role="alert">
                    <LocalizedString id="CS2M.UI.SessionLost"/>
                    <Button className={styles.dismiss} onSelect={() => trigger(mod.id, "DismissSessionLost")}>
                        <LocalizedString id="CS2M.UI.Coop.dismissView"/>
                    </Button>
                </div>
            </div>;
        case "PLAYING":
            if (summary || starting) {
                title = summary ? "CS2M.UI.Transfer.ready" : "CS2M.UI.Transfer.sync";
                break;
            }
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

    const progress = downloading ? 100 * done / total : repairing ? 100 * checked / targets :
        applying ? 100 * details.editsDone / details.editsTotal : null;
    return (
        <div className={styles.layer}>
            <div className={styles.panel} role="status">
                <div className={styles.row}>
                    <span><LocalizedString id={title}/></span>
                    {repairing && <span>{`${checked} / ${targets}`}</span>}
                    {applying && <span>{`${details.editsDone} / ${details.editsTotal}`}</span>}
                    {progress !== null && <span className={styles.percent}>{`${Math.floor(progress)}%`}</span>}
                </div>
                {progress === null && !summary && stage !== "verified" && stage !== "fallback" &&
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
                        {verifiedRate > 0 && remaining > 0 && <span>{`≈ ${duration(Math.ceil(remaining / verifiedRate))}`}</span>}
                    </div>}
                {downloading && remaining > 0 &&
                    <div className={styles.row}>
                        <span><LocalizedString id="CS2M.UI.Transfer.remaining"/></span>
                        <span>{mib(remaining)} MiB</span>
                    </div>}
                {showTimes && details && details.phase !== "Idle" && <Timings details={details}/>}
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
