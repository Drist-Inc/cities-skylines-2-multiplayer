import {memo, useEffect, useState} from "react";
import {bindValue, trigger, useValue} from "cs2/api";
import {getModule} from "cs2/modding";
import {Button, Scrollable, Tooltip} from "cs2/ui";
import {LocalizedFraction, LocalizedNumber, LocalizedString, Unit, useLocalization} from "cs2/l10n";
import {playerStatus} from "./join-game-menu";
import styles from "./coop.module.scss";
import chat from "./chat.module.scss";
import mod from "../../mod.json";

type Player = {id: number, name: string, local: boolean, cursor: boolean, marker: boolean, latency: number};
type Overview = {
    viewKey: string, reviewCount: number, reviewKey: string, reviewState: string, reviewTool: string,
    reviewSeq: number, reviewLocated: boolean, canRetry: boolean, pendingKey: string,
    host: boolean, state: string, ping: number, queue: number, pause: string, pausedBy: string,
    overlap: string, players: Player[], received: number, processed: number, gap: boolean, applied: number, failed: number,
    reason: string, outbox: number, differences: number, focus: boolean, lastPacket: number,
    population: number, lines: number, services: number, production: number, demand: number,
    money: number, hasMoney: boolean, unlimitedMoney: boolean,
    hasMoneyDelta: boolean, moneyDelta: number,
    waterCapacity: number, waterDemand: number, sewageCapacity: number, sewageDemand: number,
    garbageProduction: number
};
type Edit = {
    key: string, author: string, revision: number, sequence: number, tool: string,
    result: string, reason: string, located: boolean
};

const overview = bindValue<Overview | null>(mod.id, "CoopOverview", null);
const history = bindValue<Edit[]>(mod.id, "CoopHistory", []);
const focusFailed = bindValue<boolean>(mod.id, "FocusFailed", false);
const localSave = bindValue<string>(mod.id, "LocalSave", "");
const L = ({label}: {label: string}) => <LocalizedString id={"CS2M.UI.Coop." + label}/>;
const Value = ({label, value}: {label: string, value: string | number}) => {
    const {translate} = useLocalization();
    return <>{`${translate("CS2M.UI.Coop." + label)}\u00a0${value}`}</>;
};
const Latency = ({ms}: {ms: number}) => {
    const {translate} = useLocalization();
    return <>{ms >= 0 ? `${ms}\u00a0${translate("CS2M.UI.Coop.ms")}` : "?"}</>;
};

const ToolName = ({name}: {name: string}) => {
    const known = /^(Area|Bulldoze|Default|Net|Object|Route|Selection|Terrain|Upgrade|Water|Zone) ?Tool$/.exec(name);
    return known ? <L label={known[1].toLowerCase()}/> : <>{name || "?"}</>;
};

const reasons = new Map([
    ["Bindings recovered", "bound"],
    ["Incomplete construction bindings", "missing"],
    ["Already removed", "removed"],
    ["No host confirmation", "timeout"],
    ["Missing or deleted tool target", "unresolved"],
    ["No construction preview was generated", "noPreview"],
    ["Game rejected the preview", "gameRejected"],
    ["Game rejected the preview or an original entity was deleted", "gameRejected"],
    ["Host construction queue full", "hostFull"]
]);

const Reason = ({text}: {text: string}) => {
    if (/^(Target #\d+ changed since revision \d+|Target history expired|Changed (target|road geometry or junction) #\d+)$/.test(text))
        return <L label="stale"/>;
    if (/^(Missing target|Unsafe demolition target) #\d+$/.test(text)) return <L label="unresolved"/>;
    const label = reasons.get(text);
    return label ? <L label={label}/> : <>{text}</>;
};

const statusColor = (state: string) => {
    switch (state) {
        case "ready": case "repaired": case "applied": return styles.good;
        case "failed": case "different": case "rejected": case "expired": return styles.error;
        default: return styles.warning;
    }
};

const PauseReason = ({data}: {data: Overview}) => data.pause ? (
    <div className={styles.notice + " " + styles.row}>
        <span><L label={data.pause}/></span>
        {data.pausedBy && <span className={styles.detail}>{data.pausedBy}</span>}
    </div>
) : null;

export const CoopIcon = () => {
    const menu = getModule("game-ui/game/components/right-menu/right-menu.module.scss", "classes");
    // Keep the clicked control mounted. No panel stack or ECS entity is needed
    // to show connection telemetry.
    const [open, setOpen] = useState(false);
    const toggle = () => setOpen(previous => !previous);
    const data = useValue(overview);
    const failed = useValue(focusFailed);
    const playing = useValue(playerStatus) === "PLAYING";
    const {translate} = useLocalization();
    const visible = playing && open;
    useEffect(() => {
        if (!playing) setOpen(false);
    }, [playing]);
    useEffect(() => {
        if (!visible) return;
        trigger(mod.id, "CoopVisible", true);
        const close = (e: KeyboardEvent) => { if (e.key === "Escape") setOpen(false); };
        window.addEventListener("keydown", close);
        return () => {
            window.removeEventListener("keydown", close);
            trigger(mod.id, "CoopVisible", false);
        };
    }, [visible]);

    if (!playing || !data) return null;
    const pin = data.players.find(p => p.marker && !p.local);
    const tooltip = <div>
        <div><L label="title"/></div>
        <div className={statusColor(data.state)}><L label={data.state}/></div>
        <div className={styles.row}><L label={data.host ? "maxPing" : "ping"}/><span className={styles.detail}><Latency ms={data.ping}/></span></div>
        <div><Value label="queue" value={data.queue}/></div>
        <PauseReason data={data}/>
    </div>;
    return (
        <div className={menu.item}>
            <Tooltip direction="left" disabled={visible} tooltip={tooltip}>
                <Button variant="flat" onSelect={toggle} selected={visible}
                        aria-label={translate("CS2M.UI.Coop.title") || "CS2M"}
                        className={styles.signal + " " + statusColor(data.state)}>
                    <div className={styles.bars}>
                        <span style={{height: "6rem"}}/><span style={{height: "11rem"}}/><span style={{height: "16rem"}}/>
                    </div>
                </Button>
            </Tooltip>
            <div className={styles.badges} style={{display: visible ? "none" : "flex"}}>
                {failed && <div className={styles.overlap}><L label="noTarget"/></div>}
                {data.overlap && <div className={styles.overlap}><Value label="overlap" value={data.overlap}/></div>}
                {pin && <Button variant="flat" className={styles.pin}
                    onSelect={() => trigger(mod.id, "FocusMarker", pin.id)}><Value label="marker" value={pin.name}/></Button>}
                {!visible && data.viewKey && <Button variant="flat" className={styles.pin}
                    onSelect={() => trigger(mod.id, "ReturnView", data.viewKey)}><L label="returnView"/></Button>}
                <button className={styles.readout} onClick={toggle}>
                    <span className={statusColor(data.state)}>
                        {data.state === "ready" && data.ping >= 0 ? <Latency ms={data.ping}/> : <L label={data.state}/>}
                    </span>
                    {data.reviewCount > 0 && <span className={styles.metric + " " + styles.notice}><Value label="reviewCount" value={data.reviewCount}/></span>}
                    {data.queue > 0 && <span className={styles.metric}><Value label="queue" value={data.queue}/></span>}
                    {data.pause && <span className={styles.metric + " " + styles.notice}><L label={data.pause}/></span>}
                </button>
            </div>
            {visible && <CoopPanel onClose={() => setOpen(false)}/>}
        </div>
    );
};

const Stat = ({label, value, unit}: {label: string, value: number, unit?: Unit}) => (
    <div className={styles.row}>
        <span><L label={label}/></span>
        <span>{value >= 0 ? unit ? <LocalizedNumber value={value} unit={unit}/> : value : "?"}</span>
    </div>
);

// Use the game's raw values for both sides. Unit.Power converts tenths of a kW
// and selects the same scale for demand and supply.
const UtilityLoad = ({label, demand, capacity, unit}: {
    label: string, demand: number, capacity: number, unit: Unit
}) => {
    const known = demand >= 0 && capacity >= 0;
    const deficit = known && demand > capacity;
    const load = deficit ? 1 : known && capacity > 0 ? demand / capacity : 0;
    const tone = deficit ? styles.error : load >= 0.9 ? styles.warning : styles.good;
    const tooltip = <div>
        <div><L label="load"/></div>
        {known && <div className={styles.row}>
            <L label="balance"/>
            <span className={styles.detail + " " + tone}>
                <LocalizedNumber value={capacity - demand} unit={unit} signed/>
            </span>
        </div>}
    </div>;
    return (
        <Tooltip direction="left" disabled={!known} tooltip={tooltip}>
            <div className={styles.utility}>
                <div className={styles.row}>
                    <span><L label={label}/></span>
                    <span className={deficit ? styles.error : undefined}>
                        {known ? <LocalizedFraction value={demand} total={capacity} unit={unit}/> : "?"}
                    </span>
                </div>
                <div className={styles.track}>
                    <div className={styles.fill + " " + tone} style={{width: `${load * 100}%`}}/>
                </div>
            </div>
        </Tooltip>
    );
};

const palette = ["#33d9ff", "#4dff8d", "#ffb826", "#ff598c", "#bf8cff", "#ff8c33"];

const Players = ({players}: {players: Player[]}) => (
    <div className={styles.section}>
        <div className={styles.heading}><L label="players"/></div>
        {players.map(p => (
            <div className={styles.row} key={p.id}>
                <div className={styles.identity}>
                    <span className={styles.dot} style={{backgroundColor: palette[p.id % palette.length]}}/>
                    <span className={styles.name}>{p.name}</span>
                    {p.id === 0 && <span className={styles.tool}><L label="host"/></span>}
                    {p.local && <span className={styles.tool}><L label="you"/></span>}
                </div>
                <div className={styles.controls}>
                    {p.latency >= 0 && <span><Latency ms={p.latency}/></span>}
                    {p.marker && <Button variant="flat" className={styles.link}
                        onSelect={() => trigger(mod.id, "FocusMarker", p.id)}><L label="marker"/></Button>}
                    {!p.local && <Button variant="flat" className={styles.link} disabled={!p.cursor}
                        onSelect={() => trigger(mod.id, "FocusCursor", p.id)}><L label="cursor"/></Button>}
                </div>
            </div>
        ))}
        <div className={styles.hint}><L label="hint"/></div>
    </div>
);

export const SyncStatus = ({data}: {data: Overview}) => (
    <div className={styles.section}>
        <div className={styles.row}>
            <span className={styles.heading + " " + statusColor(data.state)}><L label={data.state}/></span>
            <div className={styles.identity}><L label={data.host ? "maxPing" : "ping"}/><span className={styles.detail}><Latency ms={data.ping}/></span></div>
        </div>
        <PauseReason data={data}/>
        {data.overlap && <div className={styles.warning}><Value label="overlap" value={data.overlap}/></div>}
        {data.lastPacket >= 0 && <div className={styles.row}>
            <span><L label="packet"/></span><span><Latency ms={data.lastPacket}/></span>
        </div>}
        {data.host ? <Stat label="revision" value={data.applied}/> : <>
            <Stat label="received" value={data.received}/>
            {data.gap && <Stat label="waitingRevision" value={data.received + 1}/>}
            {data.processed > data.applied && <Stat label="processed" value={data.processed}/>}
            <Stat label="appliedThrough" value={data.applied}/>
            <Stat label="outbox" value={data.outbox}/>
        </>}
        <Stat label="queue" value={data.queue}/>
        {data.failed > 0 && data.state !== "checking" && <div className={styles.error}>
            <div><Value label="failed" value={"#" + data.failed}/></div>
            <div><Reason text={data.reason}/></div>
        </div>}
        {data.differences > 0 && <Stat label="differences" value={data.differences}/>}
        {data.focus && <Button variant="flat" className={styles.link}
            onSelect={() => trigger(mod.id, "FocusDifference")}><L label="showDifference"/></Button>}
    </div>
);

const EditHistory = memo(({checking}: {checking: boolean}) => {
    const edits = useValue(history);
    return (
        <div className={styles.section}>
            <div className={styles.heading}><L label="history"/></div>
            {edits.length === 0 && <span className={styles.hint}><L label="empty"/></span>}
            {edits.map(edit => (
                <div key={edit.key} className={styles.edit}>
                    <div className={styles.row}>
                        <div className={styles.identity}>
                            <span className={styles.name}>{edit.author}</span>
                            <span className={styles.tool}><ToolName name={edit.tool}/></span>
                        </div>
                        <span>{edit.revision > 0 ? "#" + edit.revision : "№ " + edit.sequence}</span>
                    </div>
                    <div className={styles.row}>
                        {checking && edit.result === "failed" && edit.reason === "Incomplete construction bindings"
                            ? <span className={styles.warning}><L label="checking"/></span>
                            : <span className={statusColor(edit.result)}><L label={edit.result}/></span>}
                        {edit.located && <Button variant="flat" className={styles.link}
                            onSelect={() => trigger(mod.id, "FocusHistory", edit.key)}><L label="show"/></Button>}
                    </div>
                    {edit.reason && <div className={styles.hint}><Reason text={edit.reason}/></div>}
                </div>
            ))}
        </div>
    );
});

const LocalSave = () => {
    const status = useValue(localSave) || "";
    const saving = status === "savingLocal";
    const saved = status.startsWith("CS2M-");
    return (
        <div className={styles.save}>
            <Button className={styles.saveButton} variant="flat" disabled={saving}
                    onSelect={() => trigger(mod.id, "SaveLocal")}>
                <L label={saving ? "savingLocal" : "saveLocal"}/>
            </Button>
            {saved && <div className={styles.good}><L label="savedLocal"/></div>}
            {saved && <div className={styles.hint}>{status}</div>}
            {!saved && status && !saving && <div className={styles.notice}><L label={status}/></div>}
        </div>
    );
};

export const Recovery = ({data}: {data: Overview}) => {
    const key = data.reviewKey;
    const state = data.reviewState;
    const waiting = state === "query" || state === "waiting";
    return <>
        {data.viewKey && <div className={styles.row}>
            <Button variant="flat" className={styles.link}
                onSelect={() => trigger(mod.id, "ReturnView", data.viewKey)}><L label="returnView"/></Button>
            <Button variant="flat" className={styles.link}
                onSelect={() => trigger(mod.id, "ForgetView", data.viewKey)}><L label="dismissView"/></Button>
        </div>}
        {!key && data.pendingKey && <div className={styles.row}>
            <Value label="reviewCount" value={data.outbox}/>
            <Button variant="flat" className={styles.link}
                onSelect={() => trigger(mod.id, "FocusHistory", data.pendingKey)}><L label="show"/></Button>
        </div>}
        {key && <div className={styles.section}>
            <div className={styles.heading}><Value label="reviewCount" value={data.reviewCount}/></div>
            <div className={styles.row}>
                <span><ToolName name={data.reviewTool}/>{" № " + data.reviewSeq}</span>
                {data.reviewLocated && <Button variant="flat" className={styles.link}
                    onSelect={() => trigger(mod.id, "FocusHistory", key)}><L label="show"/></Button>}
            </div>
            <div className={styles.hint}><L label={waiting ? "reviewWaiting" : "review_" + state}/></div>
            {!waiting && <div className={styles.row}>
                {state === "unknown" && <Button variant="flat" className={styles.link}
                    onSelect={() => trigger(mod.id, "CheckEdit", key)}><L label="checkEdit"/></Button>}
                {(state === "missing" || state === "declined") && data.canRetry &&
                    <Button variant="flat" className={styles.link}
                        onSelect={() => trigger(mod.id, "RetryEdit", key)}><L label="retryEdit"/></Button>}
                <Button variant="flat" className={styles.link}
                    onSelect={() => trigger(mod.id, "SkipEdit", key)}><L label="skipEdit"/></Button>
            </div>}
        </div>}
    </>;
};

const CoopPanel = (props: {onClose: () => void}) => {
    const data = useValue(overview);
    const failed = useValue(focusFailed);
    const status = useValue(playerStatus);
    if (!data || status !== "PLAYING") return null;
    return (
        <div className={styles.flyout}>
            <div className={styles.row + " " + styles.heading}>
                <L label="title"/>
                <button className={styles.close} onClick={props.onClose}>×</button>
            </div>
            {failed && <div className={styles.overlap}><L label="noTarget"/></div>}
            <Scrollable autoScroll={false} smooth={false} className={chat.history}>
                <Players players={data.players}/>
                <div className={styles.section}>
                    <div className={styles.heading}><L label="city"/></div>
                    <Stat label="population" value={data.population} unit={Unit.Integer}/>
                    <Stat label="lines" value={data.lines}/>
                    <Stat label="services" value={data.services}/>
                    <div className={styles.row}>
                        <span><L label="money"/></span>
                        <span className={data.hasMoney && !data.unlimitedMoney && data.money < 0 ? styles.error : undefined}>
                            {!data.hasMoney ? "?" : data.unlimitedMoney ? <L label="unlimited"/> :
                                <LocalizedNumber value={data.money} unit={Unit.Money}/>}
                        </span>
                    </div>
                    <div className={styles.row}>
                        <span><L label="moneyDelta"/></span>
                        <span className={data.hasMoneyDelta && data.moneyDelta < 0 ? styles.error : undefined}>
                            {data.hasMoneyDelta ? <LocalizedNumber value={data.moneyDelta} unit={Unit.MoneyPerHour}/> : "?"}
                        </span>
                    </div>
                    <UtilityLoad label="electricity" demand={data.demand} capacity={data.production} unit={Unit.Power}/>
                    <UtilityLoad label="water" demand={data.waterDemand} capacity={data.waterCapacity} unit={Unit.VolumePerMonth}/>
                    <UtilityLoad label="sewage" demand={data.sewageDemand} capacity={data.sewageCapacity} unit={Unit.VolumePerMonth}/>
                    <Stat label="waste" value={data.garbageProduction} unit={Unit.WeightPerMonth}/>
                    {!data.host && <LocalSave/>}
                </div>
                <Recovery data={data}/>
                <EditHistory checking={data.state === "checking"}/>
                <SyncStatus data={data}/>
            </Scrollable>
        </div>
    );
};
