import {bindValue, trigger, useValue} from "cs2/api";
import {LocalizedString} from "cs2/l10n";
import {Button} from "cs2/ui";
import mod from "../../mod.json";
import styles from "./host-recovery.module.scss";

const state = bindValue<string>(mod.id, "UpdateState", "disabled");
const target = bindValue<string>(mod.id, "AvailableVersion", "");
const updaterMissing = bindValue<boolean>(mod.id, "UpdaterMissing", false);

export const ModUpdates = ({disabled = false}: {disabled?: boolean}) => {
    const status = useValue(state);
    const version = useValue(target);
    const missing = useValue(updaterMissing);
    if (status === "disabled") return null;
    const busy = ["checking", "preparing", "queued", "unsupported"].includes(status);
    const stage = !missing && !!version && ["available", "failed", "preparing", "queued"].includes(status);
    return <div className={styles.recovery}>
        <div className={styles.updateHeading}>{`CS2M ${mod.version}${version ? " → " + version : ""} / GitHub`}</div>
        {status !== "idle" && <div className={status === "failed" ? styles.error : styles.hint}>
            <LocalizedString id={`CS2M.UI.Update.${status}`}/>
        </div>}
        {missing && <div className={styles.error}>
            <LocalizedString id="CS2M.UI.Update.missingHelper"/>
        </div>}
        <Button variant="flat" className={styles.choice} disabled={disabled || busy} onSelect={() => {
            trigger(mod.id, stage ? "StageUpdate" : "CheckUpdate");
        }}>
            <LocalizedString id={stage ? "CS2M.UI.Update.stage" : "CS2M.UI.Update.check"}/>
        </Button>
    </div>;
};
