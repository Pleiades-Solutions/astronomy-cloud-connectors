using System.Globalization;

namespace AstronomyCloud.NinaPlugin;

public static class NinaPluginText
{
    private static bool IsFrench =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals(
            "fr",
            StringComparison.OrdinalIgnoreCase);

    private static string Pick(string english, string french) => IsFrench ? french : english;

    public static string Title => "Astronomy Cloud";

    public static string Intro => Pick(
        "Every completed capture is persisted locally, then uploaded in the background without blocking your sequence.",
        "Chaque capture terminée est conservée localement, puis envoyée en arrière-plan sans bloquer votre séquence.");

    public static string Connection => Pick("Connection", "Connexion");

    public static string Connect => Pick("Connect Astronomy Cloud", "Connecter Astronomy Cloud");

    public static string Disconnect => Pick("Disconnect", "Déconnecter");

    public static string OpenApprovalPage => Pick(
        "Open approval page",
        "Ouvrir la page d’approbation");

    public static string DeviceCode => Pick("Device code:", "Code de l’appareil :");

    public static string AutomaticImport => Pick("Automatic import", "Import automatique");

    public static string QueueNewCaptures => Pick(
        "Queue newly saved N.I.N.A. captures",
        "Ajouter les nouvelles captures N.I.N.A. à la file");

    public static string DisableImportHelp => Pick(
        "Disabling this setting never removes already queued or uploaded files.",
        "Désactiver ce réglage ne supprime jamais les fichiers déjà en attente ou envoyés.");

    public static string PauseUploads => Pick("Pause uploads", "Suspendre les envois");

    public static string Resume => Pick("Resume", "Reprendre");

    public static string Queue => Pick("Queue", "File d’attente");

    public static string Pending => Pick("Pending", "En attente");

    public static string Uploading => Pick("Uploading", "Envoi");

    public static string Completed => Pick("Completed", "Terminés");

    public static string NeedsRetry => Pick("Needs retry", "À réessayer");

    public static string Advanced => Pick("Advanced", "Avancé");

    public static string ServiceUrl => Pick("Service URL", "URL du service");

    public static string BandwidthLimit => Pick(
        "Bandwidth limit (Mbps)",
        "Limite de bande passante (Mbit/s)");

    public static string BandwidthHelp => Pick(
        "0 means unlimited. Changes apply after N.I.N.A. restarts or the service URL changes.",
        "0 signifie illimité. Les modifications s’appliquent après le redémarrage de N.I.N.A. ou la modification de l’URL du service.");

    public static string Initializing => Pick(
        "Initializing Astronomy Cloud…",
        "Initialisation d’Astronomy Cloud…");

    public static string QueueInitializing => Pick(
        "The local queue is initializing.",
        "Initialisation de la file d’attente locale.");

    public static string InvalidServiceUrl => Pick(
        "Enter a valid HTTP or HTTPS Astronomy Cloud service URL.",
        "Saisissez une URL de service Astronomy Cloud HTTP ou HTTPS valide.");

    public static string DisconnectBeforeChangingUrl => Pick(
        "Disconnect before changing the Astronomy Cloud service URL.",
        "Déconnectez Astronomy Cloud avant de modifier l’URL du service.");

    public static string CapturesQueuedUploadsPaused => Pick(
        "New captures are queued locally; network uploads are paused.",
        "Les nouvelles captures sont ajoutées à la file locale ; les envois réseau sont en pause.");

    public static string CapturesQueuedAndUploaded => Pick(
        "New captures are queued and uploaded in the background.",
        "Les nouvelles captures sont ajoutées à la file et envoyées en arrière-plan.");

    public static string CaptureQueueDisabled => Pick(
        "New captures are not queued. Existing imports are preserved.",
        "Les nouvelles captures ne sont pas ajoutées à la file. Les imports existants sont conservés.");

    public static string BandwidthAppliesAfterRestart => Pick(
        "The bandwidth limit will apply after N.I.N.A. restarts or the service URL changes.",
        "La limite de bande passante s’appliquera après le redémarrage de N.I.N.A. ou la modification de l’URL du service.");

    public static string Connected => Pick(
        "Connected to Astronomy Cloud.",
        "Connecté à Astronomy Cloud.");

    public static string NotConnected => Pick(
        "Not connected. Pair this N.I.N.A. installation in your browser.",
        "Non connecté. Appairez cette installation de N.I.N.A. dans votre navigateur.");

    public static string QueueReady => Pick(
        "The durable upload queue is ready.",
        "La file d’envoi persistante est prête.");

    public static string InitializationFailed => Pick(
        "Astronomy Cloud could not initialize.",
        "L’initialisation d’Astronomy Cloud a échoué.");

    public static string QueueOpenFailed => Pick(
        "The local Astronomy Cloud queue could not be opened. Restart N.I.N.A. and try again.",
        "La file locale Astronomy Cloud n’a pas pu être ouverte. Redémarrez N.I.N.A. et réessayez.");

    public static string RequestingDeviceCode => Pick(
        "Requesting a secure device code…",
        "Demande d’un code d’appareil sécurisé…");

    public static string WaitingForApproval => Pick(
        "Approve this N.I.N.A. installation in your browser. Waiting for authorization…",
        "Approuvez cette installation de N.I.N.A. dans votre navigateur. En attente de l’autorisation…");

    public static string QueuedCapturesUploadAutomatically => Pick(
        "Queued captures upload automatically in the background.",
        "Les captures en attente sont envoyées automatiquement en arrière-plan.");

    public static string PairingCancelled => Pick(
        "Astronomy Cloud pairing was cancelled.",
        "L’appairage Astronomy Cloud a été annulé.");

    public static string PairingNotCompleted => Pick(
        "Astronomy Cloud pairing was not completed.",
        "L’appairage Astronomy Cloud n’a pas abouti.");

    public static string DisconnectedQueuePreserved => Pick(
        "Disconnected. The local queue is preserved.",
        "Déconnecté. La file locale est conservée.");

    public static string CapturesWaitForNextConnection => Pick(
        "New captures remain queued locally and will upload after the next connection.",
        "Les nouvelles captures restent dans la file locale et seront envoyées lors de la prochaine connexion.");

    public static string DisconnectFailed => Pick(
        "Astronomy Cloud could not be disconnected cleanly. Restart N.I.N.A. before reconnecting.",
        "Astronomy Cloud n’a pas pu être déconnecté correctement. Redémarrez N.I.N.A. avant de vous reconnecter.");

    public static string PauseFailed => Pick(
        "The Astronomy Cloud upload queue could not be paused.",
        "La file d’envoi Astronomy Cloud n’a pas pu être suspendue.");

    public static string UploadsResumeAfterConnection => Pick(
        "Uploads will resume after Astronomy Cloud is connected.",
        "Les envois reprendront après la connexion à Astronomy Cloud.");

    public static string ResumeFailed => Pick(
        "The Astronomy Cloud upload queue could not be resumed.",
        "La file d’envoi Astronomy Cloud n’a pas pu reprendre.");

    public static string UnsupportedExtension(string extension) => Pick(
        $"Astronomy Cloud does not currently accept .{extension} captures.",
        $"Astronomy Cloud n’accepte pas encore les captures .{extension}.");

    public static string CaptureTooLarge => Pick(
        "This capture exceeds the current Astronomy Cloud file-size limit.",
        "Cette capture dépasse la limite de taille actuelle d’Astronomy Cloud.");

    public static string QueuedCapture => Pick("Queued capture", "Capture en attente");

    public static string VerifyingChecksum => Pick(
        "Verifying the capture checksum…",
        "Vérification de la somme de contrôle de la capture…");

    public static string PreparingImport => Pick(
        "Preparing the Astronomy Cloud import…",
        "Préparation de l’import Astronomy Cloud…");

    public static string UploadingCapture => Pick(
        "Uploading a capture…",
        "Envoi d’une capture…");

    public static string FinalizingAsset => Pick(
        "Finalizing the Astronomy Cloud asset…",
        "Finalisation de la ressource Astronomy Cloud…");

    public static string CaptureImported => Pick(
        "Capture imported successfully.",
        "Capture importée avec succès.");

    public static string TransferWillResume => Pick(
        "Transfer interrupted; it will resume automatically.",
        "Transfert interrompu ; il reprendra automatiquement.");

    public static string CaptureNeedsAttention => Pick(
        "A capture needs attention.",
        "Une capture nécessite votre attention.");

    public static string ChangedCaptureQueued => Pick(
        "The changed capture was queued as a new revision.",
        "La capture modifiée a été ajoutée comme nouvelle révision.");

    public static string QueuedCaptureFailed(string errorCode) => Pick(
        $"A queued capture failed ({errorCode}).",
        $"Une capture en attente a échoué ({errorCode}).");

    public static string OpenApprovalUrl => Pick(
        "Open the displayed approval URL in your browser.",
        "Ouvrez l’URL d’approbation affichée dans votre navigateur.");

    public static string ApprovalCodeExpired => Pick(
        "The approval code expired. Select Connect to request a new one.",
        "Le code d’approbation a expiré. Sélectionnez Connecter pour en demander un nouveau.");

    public static string AuthorizationDeclined => Pick(
        "The Astronomy Cloud authorization was declined.",
        "L’autorisation Astronomy Cloud a été refusée.");

    public static string PairingRejected => Pick(
        "Astronomy Cloud rejected the pairing request. Verify your account and try again.",
        "Astronomy Cloud a rejeté la demande d’appairage. Vérifiez votre compte et réessayez.");

    public static string CloudUnreachable => Pick(
        "Astronomy Cloud is unreachable. Check the network and service URL, then try again.",
        "Astronomy Cloud est inaccessible. Vérifiez le réseau et l’URL du service, puis réessayez.");

    public static string PairingFailed => Pick(
        "Astronomy Cloud pairing failed. Try again or restart N.I.N.A.",
        "L’appairage Astronomy Cloud a échoué. Réessayez ou redémarrez N.I.N.A.");

    public static string CaptureQueueAddFailed => Pick(
        "A completed capture could not be added to the Astronomy Cloud queue.",
        "Une capture terminée n’a pas pu être ajoutée à la file Astronomy Cloud.");
}
