import {getModule, ModRegistrar} from "cs2/modding";
import {menuRoot, MenuUIExtensions, PauseMenuCSMExtend} from "extends/main-menu";
import {JoinGameMenu} from "./screens/join-game-menu";
import {HostGameMenu} from "./screens/host-game-menu";
import {ChatIcon, ChatPanel, ResyncIcon} from "./screens/chat";
import {CoopIcon} from "./screens/coop";
import {MapIndicators} from "./screens/map-indicators";
import {MapProgressOverlay} from "./screens/map-progress";

const register: ModRegistrar = (moduleRegistry) => {
    moduleRegistry.extend('game-ui/common/input/button/labeled-icon-button.tsx', 'LabeledIconButton', PauseMenuCSMExtend);
    moduleRegistry.add('cs2m/screens/join-game-menu.tsx', JoinGameMenu);
    moduleRegistry.add('cs2m/screens/host-game-menu.tsx', HostGameMenu);

    moduleRegistry.extend('game-ui/menu/components/menu-ui.tsx', 'MenuUI', menuRoot("join"));
    moduleRegistry.extend('game-ui/overlay/overlay-ui.tsx', 'OverlayUI', MapProgressOverlay);
    moduleRegistry.extend('game-ui/menu/components/pause-menu/pause-menu.tsx', 'PauseMenu', menuRoot("host"));
    moduleRegistry.extend('game-ui/common/animations/transition-group-coordinator.tsx', 'TransitionGroupCoordinator', MenuUIExtensions);

    moduleRegistry.append('Game', MapIndicators);
    moduleRegistry.append('GameBottomRight', CoopIcon);
    moduleRegistry.append('GameBottomRight', ResyncIcon);
    moduleRegistry.append('GameBottomRight', ChatIcon);
    getModule('game-ui/game/components/game-panel-renderer.tsx', 'gamePanelComponents')['CS2M.UI.ChatPanel'] = ChatPanel;
}

export default register;
