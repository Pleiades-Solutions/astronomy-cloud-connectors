using System.Globalization;

namespace AstronomyCloud.Sync.Gui;

internal static class GuiText
{
    private static bool IsFrench =>
        string.Equals(
            CultureInfo.CurrentUICulture.TwoLetterISOLanguageName,
            "fr",
            StringComparison.OrdinalIgnoreCase);

    private static string Pick(string english, string french) =>
        IsFrench ? french : english;

    public static string AppName => "Astronomy Cloud Sync";
    public static string ConnectAccount =>
        Pick("Connect my account", "Connecter mon compte");
    public static string ScanAgain =>
        Pick("Check my computer again", "Vérifier à nouveau mon ordinateur");
    public static string InstallAll =>
        Pick(
            "Set up detected apps automatically",
            "Configurer automatiquement les applications détectées");
    public static string ChooseCaptureFolder =>
        Pick("Choose my capture folder", "Choisir mon dossier de clichés");
    public static string StartImporting =>
        Pick("Start importing", "Commencer l’import");
    public static string PauseUploads =>
        Pick("Pause uploads", "Suspendre les envois");
    public static string ResumeUploads =>
        Pick("Resume uploads", "Reprendre les envois");
    public static string RetryUploads =>
        Pick("Try failed uploads again", "Réessayer les envois en échec");
    public static string InstallUpdate =>
        Pick("Install update", "Installer la mise à jour");
    public static string PostponeUpdate =>
        Pick("Later", "Plus tard");
    public static string DownloadingUpdate =>
        Pick(
            "Downloading and verifying the update…",
            "Téléchargement et vérification de la mise à jour…");
    public static string InstallingUpdate =>
        Pick(
            "The updater is ready. Astronomy Cloud Sync will close, update, and reopen automatically.",
            "Le programme de mise à jour est prêt. Astronomy Cloud Sync va se fermer, se mettre à jour et se rouvrir automatiquement.");
    public static string UpdateFailed =>
        Pick(
            "The update could not be prepared. Check your internet connection and try again.",
            "Impossible de préparer la mise à jour. Vérifiez votre connexion Internet puis réessayez.");
    public static string Intro =>
        Pick(
            "Save your astronomy captures automatically. Setup takes only a minute.",
            "Sauvegardez automatiquement vos clichés astronomiques. L’installation ne prend qu’une minute.");
    public static string AdditiveSafety =>
        Pick(
            "Astronomy Cloud only adds new files. It never deletes originals from your computer or files already in the Cloud.",
            "Astronomy Cloud ajoute uniquement de nouveaux fichiers. L’application ne supprime jamais les originaux de votre ordinateur ni les fichiers déjà présents dans le Cloud.");
    public static string AccountStep =>
        Pick("1. Connect your account", "1. Connectez votre compte");
    public static string SoftwareStep =>
        Pick(
            "2. Connect your astronomy software",
            "2. Connectez vos logiciels d’astronomie");
    public static string FolderStep =>
        Pick(
            "3. Choose where your captures are saved",
            "3. Choisissez où vos clichés sont enregistrés");
    public static string BackgroundStep =>
        Pick(
            "4. Automatic background sync",
            "4. Synchronisation automatique en arrière-plan");
    public static string ImportsStep =>
        Pick("5. Your imports", "5. Vos imports");
    public static string Loading => Pick("Loading…", "Chargement…");
    public static string AlreadyRunning =>
        Pick(
            "Astronomy Cloud Sync is already running in the background.",
            "Astronomy Cloud Sync fonctionne déjà en arrière-plan.");
    public static string StartFailed =>
        Pick(
            "Astronomy Cloud Sync could not start. Close and reopen the app to try again.",
            "Impossible de démarrer Astronomy Cloud Sync. Fermez puis rouvrez l’application pour réessayer.");
    public static string Connected =>
        Pick("Connected. Your account is ready.", "Connecté. Votre compte est prêt.");
    public static string ConnectionFailed =>
        Pick(
            "We could not connect your account. Check your internet connection and try again.",
            "Impossible de connecter votre compte. Vérifiez votre connexion Internet puis réessayez.");
    public static string FolderPickerTitle =>
        Pick(
            "Choose an astronomy capture folder",
            "Choisissez un dossier de clichés astronomiques");
    public static string CheckingFolder =>
        Pick(
            "Checking the files already in this folder…",
            "Vérification des fichiers déjà présents dans ce dossier…");
    public static string FolderUnavailable =>
        Pick(
            "This folder cannot be synchronized. Choose a different capture folder.",
            "Ce dossier ne peut pas être synchronisé. Choisissez un autre dossier de clichés.");
    public static string ImportStarted =>
        Pick(
            "Import started. New captures will be added automatically.",
            "L’import a commencé. Les nouveaux clichés seront ajoutés automatiquement.");
    public static string FolderAddFailed =>
        Pick(
            "The folder could not be added.",
            "Impossible d’ajouter ce dossier.");
    public static string NoCaptureFolders =>
        Pick(
            "No capture folder is synchronized yet.",
            "Aucun dossier de clichés n’est encore synchronisé.");
    public static string StopSynchronizing =>
        Pick("Stop synchronizing", "Ne plus synchroniser");
    public static string StoppingFolderSync =>
        Pick(
            "Stopping synchronization for this folder…",
            "Arrêt de la synchronisation de ce dossier…");
    public static string FolderSyncStopped =>
        Pick(
            "This folder is no longer synchronized. Existing Cloud files were not deleted.",
            "Ce dossier n’est plus synchronisé. Les fichiers déjà présents dans le Cloud n’ont pas été supprimés.");
    public static string FolderRemoveFailed =>
        Pick(
            "Synchronization could not be stopped for this folder. Try again.",
            "Impossible d’arrêter la synchronisation de ce dossier. Réessayez.");
    public static string BackgroundPausing =>
        Pick(
            "Pausing background sync while this window opens…",
            "Mise en pause de la synchronisation en arrière-plan pendant l’ouverture de cette fenêtre…");
    public static string BackgroundPaused =>
        Pick(
            "Background sync is paused while this window is open. It will resume automatically when you close it.",
            "La synchronisation en arrière-plan est en pause tant que cette fenêtre est ouverte. Elle reprendra automatiquement lorsque vous la fermerez.");
    public static string BackgroundWaiting =>
        Pick(
            "Connect your account and add a first capture folder. Background sync will then be set up automatically.",
            "Connectez votre compte et ajoutez un premier dossier de clichés. La synchronisation en arrière-plan sera ensuite configurée automatiquement.");
    public static string BackgroundPreparing =>
        Pick(
            "Setting up automatic background sync…",
            "Configuration de la synchronisation automatique en arrière-plan…");
    public static string BackgroundReady =>
        Pick(
            "Ready. You can close this window: imports will continue automatically without a terminal.",
            "Prêt. Vous pouvez fermer cette fenêtre : les imports continueront automatiquement sans terminal.");
    public static string BackgroundMoveToApplications =>
        Pick(
            "Move Astronomy Cloud Sync to the Applications folder, then reopen it. Background sync cannot use an app launched from the installer image.",
            "Déplacez Astronomy Cloud Sync dans le dossier Applications, puis rouvrez l’application. La synchronisation ne peut pas utiliser une app lancée depuis l’image d’installation.");
    public static string MoveToApplicationsBeforeSetup =>
        Pick(
            "Move Astronomy Cloud Sync to the Applications folder and reopen it before setting up your astronomy apps.",
            "Déplacez Astronomy Cloud Sync dans le dossier Applications et rouvrez l’application avant de configurer vos logiciels d’astronomie.");
    public static string BackgroundUnavailable =>
        Pick(
            "Automatic background sync is unavailable in this copy. Reinstall Astronomy Cloud Sync with the official installer.",
            "La synchronisation automatique en arrière-plan n’est pas disponible dans cette copie. Réinstallez Astronomy Cloud Sync avec l’installateur officiel.");
    public static string BackgroundSetupFailed =>
        Pick(
            "Automatic background sync could not be enabled. Keep this window open to continue importing, then try again.",
            "Impossible d’activer la synchronisation automatique en arrière-plan. Gardez cette fenêtre ouverte pour continuer les imports, puis réessayez.");
    public static string BackgroundStillRunning =>
        Pick(
            "The existing background sync could not be paused. Close this window and try again in a moment.",
            "La synchronisation en arrière-plan existante n’a pas pu être mise en pause. Fermez cette fenêtre puis réessayez dans un instant.");
    public static string BackgroundStarting =>
        Pick(
            "The window is closing. Background sync is starting…",
            "La fenêtre se ferme. Démarrage de la synchronisation en arrière-plan…");
    public static string BackgroundStartFailed =>
        Pick(
            "Automatic background sync could not be restarted, so this window will stay open. Close it again to retry.",
            "Impossible de redémarrer la synchronisation automatique en arrière-plan, cette fenêtre reste donc ouverte. Fermez-la à nouveau pour réessayer.");
    public static string TransferStatusUnavailable =>
        Pick(
            "Transfer status unavailable.",
            "L’état des transferts est indisponible.");
    public static string ConnectPrompt =>
        Pick(
            "Connect once in your browser. You will not need to copy passwords or keys.",
            "Connectez-vous une seule fois dans votre navigateur. Aucun mot de passe ni aucune clé ne seront à copier.");
    public static string SettingUpApps =>
        Pick(
            "Setting up your astronomy apps…",
            "Configuration de vos applications d’astronomie…");
    public static string LookingForApps =>
        Pick(
            "Looking for supported astronomy apps…",
            "Recherche des applications d’astronomie compatibles…");
    public static string AppScanFailed =>
        Pick(
            "Automatic setup could not check your apps. You can safely try again.",
            "La configuration automatique n’a pas pu vérifier vos applications. Vous pouvez réessayer sans risque.");
    public static string NoAppsFound =>
        Pick(
            "No supported astronomy app was found. Folder synchronization is ready without any extra setup.",
            "Aucune application d’astronomie compatible n’a été trouvée. La synchronisation de dossier est prête sans configuration supplémentaire.");
    public static string AppsFound =>
        Pick(
            "We found these apps. Astronomy Cloud can configure them for you.",
            "Ces applications ont été détectées. Astronomy Cloud peut les configurer pour vous.");
    public static string Retry => Pick("Try again", "Réessayer");
    public static string Setup => Pick("Set up", "Configurer");
    public static string StateDetected => Pick("Detected", "Détecté");
    public static string StateInstalled => Pick("Installed", "Installé");
    public static string StateError => Pick("Error", "Erreur");
    public static string StateUnknown => Pick("Unknown", "Inconnu");
    public static string AstronomySoftware =>
        Pick("Astronomy software", "Logiciels d’astronomie");
    public static string AutomaticSetupCheckFailed =>
        Pick(
            "Automatic setup could not check your installed astronomy apps.",
            "La configuration automatique n’a pas pu vérifier les applications d’astronomie installées.");
    public static string AutomaticSetupUnavailable =>
        Pick(
            "Automatic setup is unavailable. Reinstall Astronomy Cloud Sync.",
            "La configuration automatique est indisponible. Réinstallez Astronomy Cloud Sync.");
    public static string SetupFailed =>
        Pick(
            "Setup did not finish. You can safely try again.",
            "La configuration ne s’est pas terminée. Vous pouvez réessayer sans risque.");
    public static string NinaReady =>
        Pick(
            "New captures can be sent to Astronomy Cloud automatically.",
            "Les nouveaux clichés peuvent être envoyés automatiquement vers Astronomy Cloud.");
    public static string NinaRestart =>
        Pick(
            "Restart N.I.N.A. once. Astronomy Cloud will open your browser automatically to connect the plugin.",
            "Redémarrez N.I.N.A. une fois. Astronomy Cloud ouvrira automatiquement votre navigateur pour connecter le plugin.");
    public static string NinaUnavailable =>
        Pick(
            "N.I.N.A. was found, but automatic setup is unavailable in this copy.",
            "N.I.N.A. a été détecté, mais la configuration automatique est indisponible dans cette installation.");
    public static string NinaDetected =>
        Pick(
            "N.I.N.A. was found and is ready for one-click setup.",
            "N.I.N.A. a été détecté et peut être configuré en un clic.");
    public static string IntegrationVersionUnavailable =>
        Pick(
            "Automatic setup is not available for this app version.",
            "La configuration automatique n’est pas disponible pour cette version de l’application.");
    public static string PixInsightScriptsDirectoryUnknown =>
        Pick(
            "PixInsight was found, but its scripts folder could not be identified. Open PixInsight once, then try again.",
            "PixInsight a été détecté, mais son dossier de scripts n’a pas pu être identifié. Ouvrez PixInsight une fois, puis réessayez.");
    public static string PixInsightScriptsDirectoryNotWritable =>
        Pick(
            "Astronomy Cloud cannot write to the PixInsight scripts folder. Reopen the signed installer with administrator permission, then try again.",
            "Astronomy Cloud ne peut pas écrire dans le dossier de scripts de PixInsight. Rouvrez l’installateur signé avec les droits administrateur, puis réessayez.");
    public static string IntegrationReady =>
        Pick(
            "Astronomy Cloud is ready in this app.",
            "Astronomy Cloud est prêt dans cette application.");
    public static string IntegrationFirstUploadPairing =>
        Pick(
            "Setup is ready. Your browser will open on the first upload to connect Astronomy Cloud.",
            "La configuration est prête. Votre navigateur s’ouvrira au premier envoi pour connecter Astronomy Cloud.");
    public static string JupyterRestart =>
        Pick(
            "Restart the Jupyter kernel once. Your browser will open on the first upload to connect Astronomy Cloud.",
            "Redémarrez une fois le noyau Jupyter. Votre navigateur s’ouvrira au premier envoi pour connecter Astronomy Cloud.");
    public static string IntegrationDetected =>
        Pick(
            "This app was found and is ready for one-click setup.",
            "Cette application a été détectée et peut être configurée en un clic.");
    public static IReadOnlyList<string> FileSizeUnits =>
        IsFrench
            ? ["o", "Ko", "Mo", "Go", "To"]
            : ["B", "KB", "MB", "GB", "TB"];

    public static string PairingCode(string code) =>
        IsFrench
            ? $"Saisissez le code {code} dans votre navigateur."
            : $"Enter code {code} in your browser.";

    public static string UpdateAvailable(string version) =>
        IsFrench
            ? $"La version {version} d’Astronomy Cloud Sync est disponible. Voulez-vous l’installer maintenant ?"
            : $"Astronomy Cloud Sync {version} is available. Would you like to install it now?";

    public static string PreviewReady(long fileCount, string size)
    {
        var formattedCount = fileCount.ToString("N0", CultureInfo.CurrentUICulture);
        if (IsFrench)
        {
            var noun = fileCount == 1 ? "fichier existant" : "fichiers existants";
            return $"Prêt à importer {formattedCount} {noun} ({size}), puis à synchroniser ce dossier.";
        }

        var englishNoun = fileCount == 1 ? "existing file" : "existing files";
        return $"Ready to import {formattedCount} {englishNoun} ({size}), then keep this folder synchronized.";
    }

    public static string TransferStatus(
        int uploading,
        int waiting,
        int failed,
        int imported) =>
        IsFrench
            ? $"Envoi : {uploading:N0} · En attente : {waiting:N0} · À vérifier : {failed:N0} · Importés : {imported:N0}"
            : $"Uploading: {uploading:N0} · Waiting: {waiting:N0} · Need attention: {failed:N0} · Imported: {imported:N0}";

    public static string SettingUp(string applicationName) =>
        IsFrench
            ? $"Configuration de {applicationName}…"
            : $"Setting up {applicationName}…";

    public static string FormatFileSize(double value, string unit) =>
        $"{value.ToString("0.##", CultureInfo.CurrentUICulture)} {unit}";
}
