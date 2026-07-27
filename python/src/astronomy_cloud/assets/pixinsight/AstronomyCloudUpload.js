#feature-id    AstronomyCloudUpload : Utilities > Astronomy Cloud Upload

#feature-info  Uploads the saved active image to Astronomy Cloud. If the image has \
               unsaved changes, a temporary XISF export is created only after explicit \
               confirmation.

#include <pjsr/CryptographicHash.jsh>
#include <pjsr/ProcessExitStatus.jsh>
#include <pjsr/StdButton.jsh>
#include <pjsr/StdIcon.jsh>
#include <pjsr/UndoFlag.jsh>

#define TITLE "Astronomy Cloud Upload"
#define VERSION "1.0.1"

const SETUP_EXECUTABLE = "__ASTRONOMY_CLOUD_SETUP_EXECUTABLE__";

function connectorInstallCommand()
{
   return "python -m pip install \"astronomy-cloud @ "
        + "https://github.com/Pleiades-Solutions/"
        + "astronomy-cloud-connectors/archive/refs/tags/v0.2.0.tar.gz"
        + "#subdirectory=python\"";
}

function temporaryExportPath( window )
{
   let identifier = window.mainView.id.replace( /[^A-Za-z0-9_-]/g, "_" );
   return File.systemTempDirectory + "/astronomy-cloud-" + identifier + "-"
        + (new Date()).getTime().toString() + ".xisf";
}

function exportTemporaryXisf( window, path )
{
   let image = window.mainView.image;
   let temporaryWindow = new ImageWindow(
      image.width,
      image.height,
      image.numberOfChannels,
      window.bitsPerSample,
      window.isFloatSample,
      image.isColor,
      "AstronomyCloudTemporaryExport"
   );
   try
   {
      temporaryWindow.mainView.beginProcess( UndoFlag_NoSwapFile );
      temporaryWindow.mainView.image.assign( image );
      temporaryWindow.mainView.endProcess();
      temporaryWindow.keywords = window.keywords;
      if ( !temporaryWindow.saveAs(
         path,
         false /*queryOptions*/,
         false /*allowMessages*/,
         true /*strict*/,
         false /*verifyOverwrite*/
      ) )
         throw new Error( "Unable to create the temporary XISF export." );
   }
   finally
   {
      temporaryWindow.forceClose();
   }
}

function processText( value )
{
   if ( value === undefined || value === null )
      return "";
   if ( typeof value == "string" )
      return value;
   return value.utf8ToString();
}

function sourceKey( identity )
{
   let normalized = File.windowsPathToUnix( identity );
   let digest = (new CryptographicHash( CryptographicHash_SHA256 ))
      .hash( normalized )
      .toHex();
   return "pixinsight:" + digest;
}

function uploadFile( path, identity, importName )
{
   let process = new ExternalProcess();
   let arguments = [
      "--embedded-connector-cli", "PIXINSIGHT_PLUGIN",
      "--connection-type", "PIXINSIGHT_PLUGIN",
      "upload", path,
      "--source-type", "PIXINSIGHT_PLUGIN",
      "--source-key", sourceKey( identity ),
      "--relative-path", importName,
      "--name", importName
   ];
   try
   {
      process.start( SETUP_EXECUTABLE, arguments );
   }
   catch ( error )
   {
      throw new Error(
         "The Astronomy Cloud connector could not be started. Re-run the "
         + "signed Astronomy Cloud installer. For an advanced manual repair, "
         + "install it with " + connectorInstallCommand() + ". "
         + error.toString()
      );
   }
   while ( !process.waitForFinished( 250 ) )
      CoreApplication.processEvents();

   if ( process.exitStatus == ProcessExitStatus_Crash || process.exitCode != 0 )
   {
      let detail = processText( process.stderr ).trim();
      throw new Error(
         detail.length > 0
            ? detail
            : "The astronomy-cloud command failed with exit code "
              + process.exitCode.toString() + "."
      );
   }
}

function main()
{
   let window = ImageWindow.activeWindow;
   if ( window.isNull )
      throw new Error( "No active image is available." );

   let path = window.filePath;
   let identity = path.length > 0 ? path : "view:" + window.mainView.id;
   let importName = path.length > 0
      ? File.extractNameAndSuffix( path )
      : window.mainView.id + ".xisf";
   let temporary = path.length == 0 || !File.exists( path ) || window.isModified;
   if ( temporary )
   {
      let answer = new MessageBox(
         "The active image is not saved in its current state.<br/><br/>"
         + "Export a temporary XISF copy and upload that copy?",
         TITLE,
         StdIcon_Question,
         StdButton_Yes,
         StdButton_Cancel
      ).execute();
      if ( answer != StdButton_Yes )
         return;
      path = temporaryExportPath( window );
      exportTemporaryXisf( window, path );
   }

   let uploaded = false;
   try
   {
      uploadFile( path, identity, importName );
      uploaded = true;
      new MessageBox(
         "The image was uploaded to Astronomy Cloud.",
         TITLE,
         StdIcon_Information,
         StdButton_Ok
      ).execute();
   }
   finally
   {
      if ( temporary && uploaded && File.exists( path ) )
         File.remove( path );
   }
}

try
{
   main();
}
catch ( error )
{
   new MessageBox(
      error.toString(),
      TITLE,
      StdIcon_Error,
      StdButton_Ok
   ).execute();
}
