# Attività da completare

[![Italiano](https://img.shields.io/badge/Lingua-Italiano-green.svg)](TODO.it.md)
[![English](https://img.shields.io/badge/Language-English-blue.svg)](TODO.md)

---

## UI, UX e Rifiniture Visive

- [ ] **TASK-0046** [Alta] Modalità Privacy / Anti-Sbircio (Blur Mode / Screen Share Shield)
  - **Descrizione**: Aggiungere una modalità privacy ad attivazione rapida (pulsante nella barra del titolo o scorciatoia `Alt+P`) che applica una sfocatura CSS (`filter: blur(5px)`) su messaggi, anteprime recenti nella sidebar, immagini/video e nomi dei contatti.
  - **Interazione**: Il contenuto sfocato viene svelato temporaneamente e in modo fluido solo al passaggio del puntatore del mouse (`:hover`).
  - **Utilità**: Protegge la riservatezza delle conversazioni in ufficio, in luoghi pubblici o durante la condivisione dello schermo (Teams, Zoom, Google Meet).
  - **Impatto**: Alto | **Sforzo**: Basso

- [ ] **TASK-0048** [Media] Blocco dell'Applicazione con PIN / Master Password (App Lock)
  - **Descrizione**: Possibilità di proteggere HidaChat con un PIN o password all'avvio o dopo un periodo configurabile di inattività (es. 5, 15, 30 minuti), oltre alla possibilità di bloccare istantaneamente la schermata con `Ctrl+L`.
  - **Implementazione**: Overlay modale WPF che oscura la finestra e disabilita le WebView2 fino all'inserimento del PIN corretto (memorizzato con hash sicuro in `settings.json`).
  - **Impatto**: Medio-Alto | **Sforzo**: Medio

- [ ] **TASK-0049** [Media] Quick Switcher & Command Palette (`Ctrl+K`)
  - **Descrizione**: Finestra modale di ricerca e navigazione rapida a scomparsa (`Ctrl+K` o `Ctrl+P`) in stile VS Code / Ferdium per:
    - Passare al volo tra gli account attivi digitando il nome.
    - Aprire le impostazioni o cambiare lingua/tema da tastiera.
    - Attivare al volo modalità privacy, traduzioni o ricaricare la scheda.
  - **Impatto**: Medio | **Sforzo**: Medio

- [ ] **TASK-0097** [Bassa] Mancata notifica PropertyChanged di CanAddAccount in LoadAccountsAsync e CreateDefaultAccountAsync
  - **File**: `AccountManager.vb` (metodi `LoadAccountsAsync`, `CreateDefaultAccountAsync`)
  - **Problema / Esigenza**: Al termine del caricamento da `settings.json` o nella creazione dell'account predefinito, la mancata emissione tempestiva di `NotifyPropertyChanged(NameOf(CanAddAccount))` può lasciare il pulsante di aggiunta account abilitato nell'interfaccia anche se sono già presenti 3 account (limite massimo predefinito).
  - **Fix da implementare**: Assicurarsi che in tutti i percorsi di completamento di `LoadAccountsAsync` e `CreateDefaultAccountAsync` vengano sollevati `NotifyPropertyChanged(NameOf(CanAddAccount))`, `NotifyPropertyChanged(NameOf(HasExcessAccounts))` e `NotifyPropertyChanged(NameOf(ExcessAccountsCount))`.
  - **Test di accettazione**: Avviare l'applicazione con 3 account già censiti e verificare che il pulsante "+" risulti immediatamente disabilitato all'avvio.
  - **Priorità**: P3 (Gravità bassa) | **Impatto**: Basso | **Sforzo**: Basso

- [ ] **TASK-0143** [Media] Consentire lo spostamento e il riordino della posizione degli account nella barra schede e nelle impostazioni
  - **File**: `AccountManager.vb`, `MainWindow.xaml`, `MainWindow.xaml.vb`, `SettingsWindow.xaml`, `SettingsWindow.xaml.vb`, `Localization.vb`
  - **Problema / Esigenza**: Attualmente gli account vengono mostrati esclusivamente in ordine di creazione, senza alcuna possibilità per l'utente di modificarne la posizione nella barra delle schede di `MainWindow` o nell'elenco account di `SettingsWindow`.
  - **Fix da implementare**:
    - Aggiungere un metodo `MoveAccountAsync` (o di scambio/riordino indice) in `AccountManager.vb` che aggiorni l'ordine della collezione `_accounts` senza disporre o ricaricare le istanze WebView2 attive e salvi il nuovo ordine in `settings.json` (rispettando i controlli di sicurezza `_loadFailed`).
    - Supportare il riordino sia in `MainWindow` (`AccountsList`, es. drag-and-drop delle schede e/o menu contestuale Sposta a sinistra / Sposta a destra) sia in `SettingsWindow` (`AccountsList`, es. pulsanti Sposta su / Sposta giù o drag-and-drop).
    - Mantenere sincronizzati `MainWindow` e `SettingsWindow` al cambio d'ordine degli account, preservando la selezione dell'account attivo.
    - Aggiungere le relative etichette/tooltip localizzati in tutti i 5 dizionari di `Localization.vb` (`en`, `it`, `fr`, `es`, `de`).
  - **Test di accettazione**: Riordinare gli account sia da `MainWindow` che da `SettingsWindow`; verificare che le sessioni WebView2 attive restino intatte senza ricaricamenti, che la scheda attiva resti selezionata e che il nuovo ordine venga mantenuto dopo il riavvio dell'applicazione.
  - **Priorità**: P2 (Gravità media) | **Impatto**: Medio | **Sforzo**: Basso-Medio

## Integrazione Piattaforme

- [ ] **TASK-0051** [Alta] Estensione a Nuove Piattaforme Web (Microsoft Teams, Slack)
  - **Descrizione**: Estendere l'architettura `AppAccounts` per consentire all'utente di aggiungere schede per **Microsoft Teams** (`https://teams.microsoft.com/v2/`) o **Slack** (`https://app.slack.com/client`) con icone vettoriali e temi dedicati. (Nota: integrazione Discord completata e verificata in TASK-0115).
  - **Impatto**: Alto | **Sforzo**: Medio

- [ ] **TASK-0113** [Bassa] Integrazione e supporto nativo per la chat Microsoft Teams (Teams Web)
  - **File**: `PlatformDefinition.vb`, `AppAccounts.vb`, `SettingsWindow.xaml`, `SettingsWindow.xaml.vb`, `Scripts/notification.js`
  - **Problema / Esigenza**: Consentire agli utenti di aggiungere e gestire account per **Microsoft Teams** direttamente all'interno di HidaChat, affiancandolo a WhatsApp, Telegram e Discord per una gestione unificata della messaggistica di lavoro e collaborazione.
  - **Specifiche & Soluzione da implementare**:
    - **Modello Piattaforma (`PlatformDefinition.vb`)**:
      - Aggiungere il valore `Teams` (o `MicrosoftTeams`) all'enumerazione `ChatPlatform`.
      - Creare la classe `TeamsPlatformDefinition` con URL predefinito (`https://teams.microsoft.com/v2/`), colore distintivo brand indigo/viola (`#505ac9` / `#6264a7`) e tracciato vettoriale SVG dell'icona Teams per tab, popup e indicatori.
    - **Isolamento & Autenticazione (`AppAccounts.vb`)**:
      - Profilo dedicato e isolato in `data/webview/` per preservare login Microsoft 365 / Entra ID e sessioni aziendali/personali senza contaminazione tra account.
      - Gestione dei popup di autenticazione SSO (`NewWindowRequested`) per il corretto completamento dell'accesso Microsoft OAuth.
    - **Notifiche & Badge non letti (`Scripts/notification.js`)**:
      - Intercettazione del contatore messaggi e menzioni non lette (monitoraggio titolo pagina `(N) Teams` o selettori badge attività) e propagazione a Windows Toast e al popup in-app `MessagePopup`.
    - **Interfaccia Utente (`SettingsWindow.xaml`)**:
      - Aggiunta della voce "Microsoft Teams" nel menu a tendina di selezione piattaforma account.
  - **Test di accettazione**: Aggiungere un nuovo account impostando la piattaforma "Microsoft Teams", effettuare il login su Teams Web, inviare/ricevere messaggi e verificare la corretta comparsa dei badge di notifica e del popup con icona Teams.
  - **Priorità**: P3 (Gravità bassa) | **Impatto**: Medio-Alto | **Sforzo**: Medio

- [ ] **TASK-0114** [Bassa] Integrazione e supporto nativo per la chat Facebook Messenger (Messenger Web)
  - **File**: `PlatformDefinition.vb`, `AppAccounts.vb`, `SettingsWindow.xaml`, `SettingsWindow.xaml.vb`, `Scripts/notification.js`
  - **Problema / Esigenza**: Aggiungere il supporto a **Facebook Messenger** (`https://www.messenger.com/`) come piattaforma di chat integrata in HidaChat, consentendo agli utenti di comunicare via Messenger in un'istanza WebView2 isolata e portatile.
  - **Specifiche & Soluzione da implementare**:
    - **Modello Piattaforma (`PlatformDefinition.vb`)**:
      - Aggiungere il valore `Messenger` all'enumerazione `ChatPlatform`.
      - Creare la classe `MessengerPlatformDefinition` con URL predefinito `https://www.messenger.com/`, colore identificativo blu/gradient (`#0084ff` / `#00b2ff`) e icona SVG vettoriale ufficiale (nuvola con fulmine).
    - **Isolamento & Autenticazione (`AppAccounts.vb`)**:
      - Profilo WebView2 isolato al 100% per sessioni indipendenti da altri servizi Meta (es. WhatsApp Web).
      - Gestione sicura dei cookie e salvataggio persistente in `data/webview/`.
    - **Notifiche & Badge non letti (`Scripts/notification.js`)**:
      - Rilevamento continuo dei messaggi non letti (osservatore su mutazioni titolo `(N) Messenger` o badge DOM) e bridging verso notifiche di sistema e toast personalizzati in-app.
    - **Interfaccia Utente (`SettingsWindow.xaml`)**:
      - Aggiunta di "Facebook Messenger" nell'elenco delle piattaforme selezionabili durante la creazione/modifica account.
  - **Test di accettazione**: Creare un account Messenger, accedere a `messenger.com`, verificare la ricezione di messaggi, l'incremento del badge non letti e la corretta visualizzazione di notifiche e avatar/logo della piattaforma.
  - **Priorità**: P3 (Gravità bassa) | **Impatto**: Medio-Alto | **Sforzo**: Medio

## Modernizzazione UI (Fluent Design System)

- [ ] **TASK-0136** [Bassa] Fase 7 Test UI Automatizzati: Aggiungere progetto opzionale di smoke test UI con `FlaUI.UIA3`
  - **File**: `Tests/HidaChat.UiTests/` (nuovo progetto di test, escluso dallo ZIP portabile di release)
  - **Correlato a**: TASK-0130 (`docs/ui/dependencies.md`, `docs/ui/audit-report.md` — Fase 7)
  - **Problema / Esigenza**: Attualmente la verifica UI si basa su test unitari (`HidaChat.SessionTests`) e audit statici PowerShell (`scripts/ui/`). L'aggiunta di smoke test desktop automatizzati tramite UI Automation (`FlaUI.UIA3`, licenza MIT) consentirà di intercettare automaticamente regressioni di layout, navigazione da tastiera e cambio tema.
  - **Soluzione da implementare**:
    - Creare un progetto separato `Tests/HidaChat.UiTests/HidaChat.UiTests.vbproj` con riferimento a `FlaUI.UIA3` (MIT), completamente esterno a `HidaChat.vbproj` così da non aggiungere alcuna DLL al pacchetto portabile.
    - Implementare smoke test automatizzati che avviino `HidaChat.exe --ui-showcase`, alternino i temi Chiaro/Scuro, filtrino `ModernDataGrid` tramite `SearchBox`, aprano/annullino `ConfirmDialog` con `Esc` e verifichino il confronto screenshot.
  - **Test di accettazione**: Eseguire la suite `HidaChat.UiTests` su Windows; verificare il superamento di tutti gli smoke test UIA3 e confermare che lo ZIP generato da `publish.ps1` escluda gli assembly di test.
  - **Priorità**: P3 (Gravità bassa) | **Impatto**: Medio | **Sforzo**: Medio
