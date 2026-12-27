import {bindValue, trigger, useValue} from "cs2/api";
import {LocalizedString} from "cs2/l10n";
import {Button} from "cs2/ui";
import mod from "../../mod.json";
import styles from "./host-recovery.module.scss";

const state = bindValue<string>(mod.id, "UpdateState", "disabled");
const target = bindValue<string>(mod.id, "AvailableVersion", "");

export const ModUpdates = () => {
    const status = useValue(state);
    const version = useValue(target);
    if (status === "disabled") return null;
    const busy = ["checking", "preparing", "queued", "unsupported"].includes(status);
    const ready = !!version && (status === "available" || status === "failed");
    return <div className={styles.recovery}>
        <div className={styles.updateHeading}>{`CS2M ${mod.version}${version ? " → " + version : ""} / GitHub`}</div>
        {status !== "idle" && <div className={status === "failed" ? styles.error : styles.hint}>
            <LocalizedString id={`CS2M.UI.Update.${status}`}/>
        </div>}
        {!busy && <Button variant="flat" className={styles.choice} onSelect={() => {
            trigger(mod.id, ready ? "StageUpdate" : "CheckUpdate");
        }}>
            <LocalizedString id={ready ? "CS2M.UI.Update.stage" : "CS2M.UI.Update.check"}/>
        </Button>}
    </div>;
};
