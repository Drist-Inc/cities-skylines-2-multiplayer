import {useCallback, useEffect, useRef} from "react";
import type {ChangeEvent, KeyboardEvent} from "react";
import {bindValue, trigger, useValue} from "cs2/api";
import {getModule} from "cs2/modding";
import {Button, Tooltip, Panel, PanelSection, Scrollable} from "cs2/ui";
import type {ScrollController} from "cs2/ui";
import {LocalizedNumber, LocalizedPercentage, LocalizedString, Unit, useLocalization} from "cs2/l10n";
import {setVal} from "api";
import {downloadDone, downloadRemaining, downloadSpeed, downloadTransport, playerStatus} from "./join-game-menu";
import styles from "./chat.module.scss";
import mod from "../../mod.json";

interface Message {
    timestamp: string;
    user: string;
    text: string;
}

const chatMessagesBinding = bindValue<Array<Message>>(mod.id, 'ChatMessages', []);
const currentUsernameBinding = bindValue<string>(mod.id, 'CurrentUsername');
const localChatMessageBinding = bindValue<string>(mod.id, 'LocalChatMessage');
const isClientBinding = bindValue<boolean>(mod.id, 'IsClient', false);
const resyncWaitBinding = bindValue<number>(mod.id, 'ResyncWaitSeconds', 0);
const bytesPerMiB = 1024 * 1024;

const PlayerName = ({name, active}: {name: string, active: boolean}) => {
    if (!active || name === mod.id) return <span className={styles.username}>{name}</span>;
    return (
        <Tooltip direction="left" tooltip={<LocalizedString id="CS2M.UI.Coop.cursor"/>}>
            <Button className={styles.username} variant="flat"
                    onSelect={() => trigger(mod.id, "FocusChatPlayer", name)}>{name}</Button>
        </Tooltip>
    );
};

export const ResyncIcon = () => {
    const IconButton = getModule('game-ui/common/input/button/icon-button.tsx', 'IconButton');
    const theme = getModule('game-ui/game/components/right-menu/right-menu-button.module.scss', 'classes');
    const menu = getModule('game-ui/game/components/right-menu/right-menu.module.scss', 'classes');
    const {translate} = useLocalization();
    const client = useValue(isClientBinding);
    const seconds = useValue(resyncWaitBinding);
    const status = useValue(playerStatus);
    const done = useValue(downloadDone);
    const total = done + useValue(downloadRemaining);
    const speed = useValue(downloadSpeed);
    const transport = useValue(downloadTransport);
    const transfer = status === "DOWNLOADING_MAP" || status === "LOADING_MAP";
    const waiting = status === "PLAYING" && seconds > 0;
    const busy = waiting || transfer;
    if (!client || (!transfer && status !== "PLAYING")) return null;

    const downloading = status === "DOWNLOADING_MAP" && total > 0;
    const label = translate("CS2M.UI.Resync.Button");
    const hint = translate("CS2M.UI.Resync.Hint");
    return (
        <div className={menu.item}>
            <Tooltip direction="left" disabled={busy} tooltip={<div><div>{label}</div><div>{hint}</div></div>}>
                <IconButton src="Media/Glyphs/ArrowCircular.svg" tinted={true}
                            selected={busy} disabled={busy} aria-label={label}
                            onSelect={() => { if (!busy) trigger(mod.id, "RequestResync"); }}
                            theme={theme} className={theme.toggleStates}/>
            </Tooltip>
            {busy && <div className={styles.floatingProgress}>
                {waiting && (
                    <div className={styles.progressRow}>
                        <span><LocalizedString id="CS2M.UI.Resync.Waiting"/></span>
                        <span>{Math.floor(seconds / 60)}:{String(seconds % 60).padStart(2, "0")}</span>
                    </div>
                )}
                {transfer && (
                    <div className={styles.progressRow}>
                        <span><LocalizedString id={`CS2M.UI.JoinStatus[${status}]`}/></span>
                        {downloading && <span>{transport} <LocalizedPercentage value={done} max={total}/></span>}
                    </div>
                )}
                {downloading && (
                    <div className={styles.progressRow}>
                        <span>
                            <LocalizedNumber value={done / bytesPerMiB} unit={Unit.FloatSingleFraction} signed={false}/>
                            &nbsp;/&nbsp;
                            <LocalizedNumber value={total / bytesPerMiB} unit={Unit.FloatSingleFraction} signed={false}/>
                            &nbsp;MiB
                        </span>
                        {speed > 0 && (
                            <span>
                                <LocalizedNumber value={speed / bytesPerMiB} unit={Unit.FloatSingleFraction} signed={false}/>
                                &nbsp;MiB/s
                            </span>
                        )}
                    </div>
                )}
            </div>}
        </div>
    );
};

const ChatComposer = ({onSend}: {onSend: () => void}) => {
    // The editor's StringInputField drops the placeholder and adds a translucent focus background.
    const TextInput = getModule('game-ui/common/input/text/text-input.tsx', 'TextInput');
    const {translate} = useLocalization();
    const value = useValue(localChatMessageBinding);
    const send = () => {
        if (!value.trim()) return;
        onSend();
        trigger(mod.id, "SendChatMessage");
    };

    return (
        <PanelSection>
            <TextInput className={styles.messageInput}
                       showHint={true}
                       value={value}
                       placeholder={<LocalizedString id="CS2M.UI.ChatPanel.ChatMessageInput"/>}
                       onChange={(event: ChangeEvent<HTMLInputElement>) => setVal("SetLocalChatMessage", event.target.value)}
                       onKeyDown={(event: KeyboardEvent<HTMLInputElement>) => {
                           if (event.keyCode === 13 && !event.nativeEvent?.isComposing) send();
                       }}/>
            <Button onClick={send}>{translate("CS2M.UI.ChatPanel.SendMessage")}</Button>
        </PanelSection>
    );
};

export const ChatPanel = (e: any) => {
    const LightOpaqueTheme = getModule('game-ui/common/panel/themes/light-opaque.module.scss', 'classes');
    const LifePathPanelStyle = getModule('game-ui/game/components/life-path/life-path-panel/life-path-panel.module.scss', 'classes');
    const TransitionSounds = getModule('game-ui/common/animations/transition-sounds.tsx', 'panelTransitionSounds');
    const SocialPanelLayout = getModule('game-ui/game/components/game-panel-renderer.tsx', 'SocialPanelLayout');
    const useScrollController = getModule('game-ui/common/hooks/use-scroll-controller.tsx', 'useScrollController');

    const {translate} = useLocalization();

    const chatMessages = useValue(chatMessagesBinding);
    const currentUsername = useValue(currentUsernameBinding);
    const status = useValue(playerStatus);
    const showingProgress = status === "DOWNLOADING_MAP" || status === "LOADING_MAP";
    const controller: ScrollController = useScrollController();
    const viewport = useRef<HTMLDivElement>(null);
    const followLatest = useRef(true);
    const rememberScroll = useCallback(() => {
        const view = viewport.current;
        if (view) followLatest.current = view.scrollHeight - view.offsetHeight - view.scrollTop <= 8;
    }, []);
    const scrollToLatest = useCallback(() => {
        const view = viewport.current;
        if (view && followLatest.current) controller.scrollTo(0, view.scrollHeight);
    }, [controller]);

    // Game autoScroll loops through the history. Follow new messages only while at the end.
    useEffect(() => {
        if (!followLatest.current) return;
        scrollToLatest();
        // Coherent may finish laying out wrapped messages on the next frame.
        const frame = window.requestAnimationFrame(scrollToLatest);
        return () => window.cancelAnimationFrame(frame);
    }, [chatMessages.length, showingProgress, scrollToLatest]);

    return (
        <SocialPanelLayout className={styles.socialPanelLayoutContent}>
            <Panel theme={LightOpaqueTheme}
                   header={translate("CS2M.UI.ChatPanel.Header")}
                   transitionSounds={TransitionSounds}
                   className={LifePathPanelStyle.lifePathPanel}
                   contentClassName={LifePathPanelStyle.content}
                   onClose={e.onClose}>
                <Scrollable ref={viewport} controller={controller} onScroll={rememberScroll}
                            autoScroll={false} smooth={false} className={styles.history}>
                    {chatMessages.map((message, index) => (
                        <div key={index} className={message.user === currentUsername ? styles.chatBubbleRight : styles.chatBubble}>
                            <div className={styles.content}>
                                <div className={styles.header}>
                                    <PlayerName name={message.user} active={status === "PLAYING" && message.user !== currentUsername}/>
                                    <div className={styles.timestamp}>{message.timestamp}</div>
                                </div>

                                <div className={styles.message}>
                                    <p cohinline="cohinline">
                                        {message.text}
                                    </p>
                                </div>
                            </div>
                        </div>
                    ))}
                </Scrollable>

                <ChatComposer onSend={() => {
                    followLatest.current = true;
                    scrollToLatest();
                }}/>
            </Panel>
        </SocialPanelLayout>
    );
};

export const ChatIcon = () => {
    const IconButton = getModule('game-ui/common/input/button/icon-button.tsx', 'IconButton');
    const useGamePanelState = getModule('game-ui/common/hooks/use-game-panel-state.tsx', 'useGamePanelState');
    const RightMenuButtonStyle = getModule('game-ui/game/components/right-menu/right-menu-button.module.scss', 'classes');
    const RightMenuStyle = getModule('game-ui/game/components/right-menu/right-menu.module.scss', 'classes');

    const ChatPanelState = useGamePanelState('CS2M.UI.ChatPanel');

    return (
        <div className={RightMenuStyle.item}>
            <IconButton src='Media/Game/Icons/Communications.svg'
                        selected={ChatPanelState.visible}
                        onSelect={ChatPanelState.toggle}
                        theme={RightMenuButtonStyle}
                        className={RightMenuButtonStyle.toggleStates}>
            </IconButton>
        </div>
    );
};
