import {useState} from "react";
import {bindValue, trigger, useValue} from "cs2/api";
import {LocalizedString} from "cs2/l10n";
import {Button} from "cs2/ui";
import mod from "../../mod.json";
import styles from "./host-recovery.module.scss";

const checkpoints = bindValue<string[]>(mod.id, "HostCheckpoints", []);
export const restoreStatus = bindValue<"" | "busy" | "failed">(mod.id, "RestoreStatus", "");

export const HostRecovery = () => {
    const choices = useValue(checkpoints);
    const status = useValue(restoreStatus);
    const [selected, setSelected] = useState("");
    if (!choices.length) return null;
    const confirming = selected && choices.includes(selected);
    return (
        <div className={styles.recovery}>
            <div className={styles.heading}><LocalizedString id="CS2M.UI.Recovery.title"/></div>
            {status === "busy" ? <LocalizedString id="CS2M.UI.Recovery.busy"/> :
                confirming ? <>
                    <div className={styles.label}>{selected}</div>
                    <div className={styles.hint}><LocalizedString id="CS2M.UI.Recovery.hint"/></div>
                    <div className={styles.actions}>
                        <Button variant="flat" className={styles.choice} onSelect={() => {
                            trigger(mod.id, "RestoreHost", selected);
                            setSelected("");
                        }}><LocalizedString id="CS2M.UI.Recovery.restore"/></Button>
                        <Button variant="flat" className={styles.choice} onSelect={() => setSelected("")}>
                            <LocalizedString id="CS2M.UI.Recovery.cancel"/>
                        </Button>
                    </div>
                </> : choices.map(label => (
                    <Button variant="flat" className={styles.choice} key={label}
                            onSelect={() => setSelected(label)}>{label}</Button>
                ))}
            {status === "failed" && <div className={styles.error}><LocalizedString id="CS2M.UI.Recovery.failed"/></div>}
        </div>
    );
};
