import {ReactNode, useState} from "react";
import {bindValue, useValue} from "cs2/api";
import {LocalizedString} from "cs2/l10n";
import {getModule} from "cs2/modding";
import {Button} from "cs2/ui";
import mod from "../../mod.json";
import styles from "./compatibility.module.scss";

const categories = ["Mod", "Content", "DLC"] as const;
type Category = typeof categories[number];
type Support = "Synced" | "Standard" | "Local" | "Simulation" | "Content" |
    "Unknown" | "Unsupported" | "Supported" | "KnownWorking";

interface Package {
    name: string;
    category?: Category;
    support: Support;
    version?: string;
    installed?: boolean;
    client_side: boolean;
    detail?: string;
}

const modSupport = bindValue<Package[]>(mod.id, "modSupport", []);

function categoryOf(item: Package): Category {
    return item.category ?? (item.name.startsWith("DLC: ") ? "DLC" : "Mod");
}

const PackageRow = ({item}: {item: Package}) => {
    const category = categoryOf(item);
    const name = category === "DLC" ? item.name.replace(/^DLC: /, "") : item.name;
    const status = item.client_side && item.support === "Supported" ? "Local" : item.support;
    const fallback = category !== "DLC" && status !== "Supported" && status !== "KnownWorking"
        ? "CS2M.UI.Compatibility.Hint." + status : "";
    const hint = status === "Unknown" || status === "Unsupported" ? fallback : item.detail || fallback;
    return <div className={styles.row}>
        <div className={styles.line}>
            <div className={styles.name}>{name}</div>
            {item.version && <div className={styles.version}>{item.version}</div>}
            <div className={styles.status + " " + (styles[status] || "")}>
                <LocalizedString id={"CS2M.UI.Compatibility[" + status + "]"}/>
            </div>
        </div>
        {item.installed === false && <div className={styles.inactive}>
            <LocalizedString id="CS2M.UI.Compatibility.Inactive"/>
        </div>}
        {hint && <div className={styles.hint}><LocalizedString id={hint}/></div>}
    </div>;
};

export const Compatibility = ({className, footer, restoring = false}: {
    className: string, footer: ReactNode, restoring?: boolean
}) => {
    const DetailSection = getModule("game-ui/menu/components/shared/detail-section/detail-section.tsx", "DetailSection");
    const [category, select] = useState<Category>("Mod");
    const items = useValue(modSupport);
    const visible = items.filter(item => categoryOf(item) === category)
        .sort((a, b) => Number(a.installed === false) - Number(b.installed === false));
    const header = <div className={styles.header}>
        <div className={styles.title}><LocalizedString id="CS2M.UI.Compatibility"/></div>
        <div className={styles.tabs}>
            {categories.map(tab => <Button key={tab} variant="flat" aria-pressed={tab === category}
                className={tab === category ? styles.active : styles.tab} onSelect={() => select(tab)}>
                <LocalizedString id={"CS2M.UI.Compatibility.Tab." + tab}/>
            </Button>)}
        </div>
    </div>;
    // DetailSection scrolls only its content. Reset its scroll position with each tab.
    const rows = visible.map((item, index) => <PackageRow key={item.name + "/" + index} item={item}/>);
    if (!rows.length) rows.push(<div key="empty" className={styles.row}>
        <LocalizedString id="CS2M.UI.Compatibility.Empty"/>
    </div>);
    return <DetailSection className={className} key={category}
        title={restoring ? <LocalizedString id="CS2M.UI.Recovery.busy"/> : header}
        content={restoring ? [] : rows} footer={footer}/>;
};
