import {bindValue, useValue} from "cs2/api";
import {playerStatus} from "./join-game-menu";
import mod from "../../mod.json";
import styles from "./map-indicators.module.scss";

type Indicator = {
    id: number, kind: string, x: number, y: number, angle: number,
    color: number, scale: number, text: string
};

const indicators = bindValue<Indicator[]>(mod.id, "MapIndicators", []);
const colors = ["#33d9ff", "#4df28c", "#ffb826", "#ff598c", "#bf80ff", "#ff8c33", "#ffffff"];
const percent = (value: number) => `${value * 100}%`;

const MapIndicator = ({item}: {item: Indicator}) => {
    const {x, y, angle, scale, kind, text} = item;
    const color = colors[item.color - 1] ?? "#ffffff";
    if (kind === "cursor") {
        // Only this parent moves. The pointer and caption never sample different frames.
        return <div className={styles.cursor} style={{left: percent(x), top: percent(y)}}>
            <div className={styles.dot} style={{backgroundColor: color}}/>
            {text && <div className={styles.label} style={{
                ...(x > 0.78 ? {right: "14rem"} : {left: "14rem"}),
                ...(y > 0.94 ? {bottom: "0rem"} : {top: y < 0.06 ? "0rem" : "-10rem"}),
                fontSize: `${16 * scale}rem`,
                borderLeftColor: color
            }}>{text}</div>}
        </div>;
    }

    const position = {left: percent(x), top: percent(y), transform: `scale(${scale})`};
    if (kind === "pin") return (
        <div className={styles.anchor} style={position}>
            <div className={styles.pin} style={{backgroundColor: color}}>
                <div className={styles.center}/>
            </div>
        </div>
    );
    if (kind === "arrow") return (
        <div className={styles.arrow} style={{...position, borderColor: color}}>
            <div className={styles.direction} style={{transform: `rotate(${angle}deg)`}}>
                <div className={styles.shaft} style={{backgroundColor: color}}/>
                <div className={styles.head} style={{borderColor: color}}/>
            </div>
        </div>
    );
    return null;
};

export const MapIndicators = () => {
    const playing = useValue(playerStatus) === "PLAYING";
    const items = useValue(indicators);

    if (!playing || !items.length) return null;
    return (
        <div className={styles.layer}>
            {items.map(item => <MapIndicator key={`${item.kind}-${item.id}`} item={item}/>)}
        </div>
    );
};
