import {createContext, useContext} from "react";
import {ModuleRegistryExtend} from "cs2/modding";
import {MenuButton} from "cs2/ui";
import {trigger, useValue} from "cs2/api";
import mod from "../../mod.json";
import {JoinGameMenu, joinMenuVisible} from "../screens/join-game-menu";
import {HostGameMenu, hostMenuVisible} from "../screens/host-game-menu";

export function showMultiplayerMenu() {
    trigger(mod.id, "ShowMultiplayerMenu");
}

type Menu = "join" | "host";
const MenuScope = createContext<Menu | null>(null);

export const menuRoot = (menu: Menu): ModuleRegistryExtend => Component => props => (
    <MenuScope.Provider value={menu}>
        <Component {...props}/>
    </MenuScope.Provider>
);

// Each menu has one group of five screen slots. Only replace that group, leaving
// the backdrop, pause state, dialog stack and other transition groups alone.
export const MenuUIExtensions: ModuleRegistryExtend = Component => {
    const Screens = ({menu, original}: {menu: Menu, original: any}) => {
        const visible = useValue(menu === "join" ? joinMenuVisible : hostMenuVisible);
        const active = original.children.find(Boolean);
        if (!visible || (active && active !== original.children[0])) return <Component {...original}/>;

        // The game can keep the original screen selected or switch to CS2M's
        // screen id (99). Match its parent focus scope in either case.
        const focusKey = active?.props?.focusKey ?? 99;
        const Screen = menu === "join" ? JoinGameMenu : HostGameMenu;
        // A coordinator retains exiting screens, including their input consumers.
        // Remount it at this boundary so only one screen ever owns Back and clicks.
        return <Component {...original} key={menu}><Screen key={menu} focusKey={focusKey}/></Component>;
    };

    return props => {
        const menu = useContext(MenuScope);
        const slots = props.children;
        if (!menu || !Array.isArray(slots) || slots.length !== 5) return <Component {...props}/>;
        return (
            <MenuScope.Provider value={null}>
                <Screens menu={menu} original={props}/>
            </MenuScope.Provider>
        );
    };
};

// Extend LabeledIconButton to place another button before every "ArrowRight"
// This covers both the main menu (where we could also just extend the menu), but also the in-game pause menu
// where it is not so easy to add another button.
export const PauseMenuCSMExtend : ModuleRegistryExtend = (Component) => {
    return (props) => {
        const { children, ...otherProps } = props || {};
        if (props.src == 'Media/Glyphs/ArrowRight.svg') {
            return (
                <>
                    <MenuButton onClick={showMultiplayerMenu}>Multiplayer</MenuButton>
                    <Component {...otherProps}>
                        {children}
                    </Component>
                </>

            );
        } else {
            return (
                <Component {...otherProps}>
                    {children}
                </Component>
            );
        }
    };
}
