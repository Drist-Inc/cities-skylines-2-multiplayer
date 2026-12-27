import {useState} from "react";
import {bindValue, trigger, useValue} from "cs2/api";
import {LocalizedString, useLocalization} from "cs2/l10n";
import {Button, Tooltip} from "cs2/ui";
import {InputField} from "../util/input-field";
import mod from "../../mod.json";
import map from "./map-indicators.module.scss";
import styles from "./marker-settings.module.scss";

function option<T>(name: string, initial: T) {
    return {
        binding: bindValue<T>(mod.id, name, initial),
        set: (value: T) => trigger(mod.id, "Set" + name, value)
    };
}

const ownColor = option("OwnMarkerColor", 0);
const ownSize = option("OwnMarkerSize", 100);
const otherColor = option("OtherMarkerColor", 0);
const otherSize = option("OtherMarkerSize", 100);
const sound = option("MarkerSound", false);
const arrows = option("ShowMarkerArrows", true);
const cursorLabel = option("CursorLabel", "");
const labels = option("ShowCursorLabels", true);
const labelSize = option("CursorLabelSize", 100);
const labelColor = option("CursorLabelColor", 0);

const colors = ["", "#33d9ff", "#4df28c", "#ffb826", "#ff598c", "#bf80ff", "#ff8c33", "#ffffff"];
const names = ["Player", "LightBlue", "Green", "Yellow", "Pink", "Purple", "Orange", "White"];
const L = ({id}: {id: string}) => <LocalizedString id={"CS2M.UI.Markers." + id}/>;

const Toggle = ({id, field}: {id: string, field: ReturnType<typeof option<boolean>>}) => {
    const enabled = useValue(field.binding);
    return <Button variant="flat" className={styles.toggle} aria-pressed={enabled}
                   onSelect={() => field.set(!enabled)}>
        <div className={enabled ? styles.on : styles.off}><div className={styles.handle}/></div>
        <L id={id}/>
    </Button>;
};

type Numeric = ReturnType<typeof option<number>>;
const Appearance = ({id, color, size, min = 50, max = 250}: {
    id: string, color: Numeric, size: Numeric, min?: number, max?: number
}) => {
    const {translate} = useLocalization();
    const selected = useValue(color.binding);
    const scale = useValue(size.binding);
    return <div className={styles.group}>
        <div className={styles.row}>
            <div className={styles.title}><L id={id}/></div>
            <div className={styles.size}>
                <Button variant="flat" className={styles.step} disabled={scale <= min}
                        onSelect={() => size.set(scale - 25)}>-</Button>
                <div className={styles.value}>{`${scale}%`}</div>
                <Button variant="flat" className={styles.step} disabled={scale >= max}
                        onSelect={() => size.set(scale + 25)}>+</Button>
            </div>
        </div>
        <div className={styles.palette}>
            {names.map((name, i) => {
                const label = translate("CS2M.UI.MarkerColor[" + name + "]") ?? name;
                return <Tooltip key={name} tooltip={label}>
                    <Button variant="flat" aria-label={label} aria-pressed={selected === i}
                            className={selected === i ? styles.selected : styles.swatch}
                            onSelect={() => color.set(i)}>
                        {i === 0 ? <div className={styles.auto}>{colors.slice(1, 4).map(c =>
                            <div key={c} className={styles.stripe} style={{backgroundColor: c}}/>)}</div>
                            : <div className={styles.chip} style={{backgroundColor: colors[i]}}/>}
                    </Button>
                </Tooltip>;
            })}
        </div>
    </div>;
};

const CursorSettings = ({username}: {username: string}) => {
    const label = useValue(cursorLabel.binding);
    const scale = useValue(labelSize.binding);
    const color = colors[useValue(labelColor.binding)] || colors[1];
    return <>
        <InputField label="CS2M.UI.Markers.caption" value={label} maxLength={24}
                    onChange={(text: string) => cursorLabel.set(text.slice(0, 24).replace(/[\uD800-\uDBFF]$/, ""))}/>
        <div className={styles.hint}><L id="hint"/></div>
        <div className={styles.preview}>
            <div className={map.label} style={{position: "relative", maxWidth: "100%", minWidth: 0,
                borderLeftColor: color, fontSize: 16 * scale / 100 + "rem"}}>
                {label.trim() || username || <LocalizedString id="CS2M.UI.Username"/>}
            </div>
        </div>
        <Appearance id="labels" size={labelSize} color={labelColor} min={75} max={150}/>
        <Toggle id="show" field={labels}/>
    </>;
};

export const MarkerSettings = ({username}: {username: string}) => {
    const [cursor, setCursor] = useState(false);
    return <div className={styles.panel}>
        <div className={styles.tabs}>
            <Button variant="flat" className={cursor ? styles.tab : styles.active}
                    onSelect={() => setCursor(false)}><L id="markers"/></Button>
            <Button variant="flat" className={cursor ? styles.active : styles.tab}
                    onSelect={() => setCursor(true)}><L id="cursors"/></Button>
            <Tooltip tooltip={<L id="resetHint"/>}>
                <Button variant="flat" className={styles.reset}
                        onSelect={() => trigger(mod.id, "ResetMarkers")}><L id="reset"/></Button>
            </Tooltip>
        </div>
        {cursor ? <CursorSettings username={username}/> : <>
            <Appearance id="own" size={ownSize} color={ownColor}/>
            <Appearance id="other" size={otherSize} color={otherColor}/>
            <div className={styles.row}>
                <Toggle id="arrows" field={arrows}/>
                <Toggle id="sound" field={sound}/>
            </div>
        </>}
    </div>;
};
