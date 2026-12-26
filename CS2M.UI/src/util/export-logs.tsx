import {bindValue, trigger, useValue} from "cs2/api";
import {LocalizedString} from "cs2/l10n";
import {Button} from "cs2/ui";
import mod from "../../mod.json";
import styles from "./export-logs.module.scss";

const logExportStatus = bindValue<"" | "busy" | "saved" | "failed">(mod.id, "LogExportStatus", "");

export const ExportLogs = () => {
    const status = useValue(logExportStatus);
    const busy = status === "busy";

    return (
        <div className={styles.row}>
            <Button variant="flat" className={styles.button} disabled={busy}
                    onSelect={() => trigger(mod.id, "ExportLogs")}>
                <LocalizedString id={busy ? "CS2M.UI.ExportLogs.busy" : "CS2M.UI.ExportLogs"}/>
            </Button>
            {(status === "saved" || status === "failed") && (
                <span className={styles.status} style={{color: status === "failed" ? "#ff9c99" : "#a6f2cf"}}>
                    <LocalizedString id={`CS2M.UI.ExportLogs.${status}`}/>
                </span>
            )}
        </div>
    );
};
