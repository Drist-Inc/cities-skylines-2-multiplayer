import {bindValue, trigger, useValue} from "cs2/api";
import {LocalizedString} from "cs2/l10n";
import {Button} from "cs2/ui";
import mod from "../../mod.json";
import styles from "./saved-servers.module.scss";

const servers = bindValue<string[]>(mod.id, "SavedServers", []);
const result = bindValue<string>(mod.id, "SavedServerStatus", "");
const L = ({id}: {id: string}) => <LocalizedString id={"CS2M.UI.Servers." + id}/>;

export const SavedServers = ({disabled}: {disabled: boolean}) => {
    const labels = useValue(servers);
    const status = useValue(result);
    return <div className={styles.servers}>
        <div className={styles.row}>
            <Button variant="flat" className={styles.action} disabled={disabled}
                    onSelect={() => trigger(mod.id, "SaveServer")}>
                <L id="save"/>
            </Button>
            {status && <div className={status === "saved" ? styles.success : styles.error}><L id={status}/></div>}
        </div>
        {labels.length > 0 && <div className={styles.title}><L id="title"/></div>}
        {labels.map(label => {
            const [endpoint, username] = label.split("\t");
            return <div className={styles.row} key={label}>
                <div className={styles.name}>
                    <div>{endpoint}</div>
                    <div className={styles.username}>{username}</div>
                </div>
                <Button variant="flat" className={styles.action} disabled={disabled}
                        onSelect={() => trigger(mod.id, "JoinSavedServer", label)}>
                    <L id="connect"/>
                </Button>
                <Button variant="flat" className={styles.forget} disabled={disabled}
                        onSelect={() => trigger(mod.id, "ForgetServer", label)}>
                    <L id="forget"/>
                </Button>
            </div>;
        })}
    </div>;
};
