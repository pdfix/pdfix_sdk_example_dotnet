////////////////////////////////////////////////////////////////////////////////////////////////////
// BatchCommandLog.cs
// Copyright (c) 2026 PDFix. All Rights Reserved.
////////////////////////////////////////////////////////////////////////////////////////////////////

// Example how to log the progress of a batch command (PsCommand).
//
// While PsCommand.Run() executes the actions of a batch, the SDK updates the document's
// progress control: it sets the text to the title of the running action (and to details of
// long running steps) and emits kEventProgressDidChange. PDFix Desktop shows the same text in its
// status bar. This example writes it to a log instead:
//
//   [00:00.000] [  0%] Delete Annotations (TrapNet, PrinterMark)
//   [00:00.000] [  3%] Fix Parent Tree (Initial repair)
//   [00:00.000] [  5%] AutoTag (Preflight, Preserve Existing Tags)
//   ...
//
// After the run, PsCommand.SaveOutputToStream() returns a JSON with the result (status and
// report of changes) of every action, which is appended to the log as a summary:
//
//   Summary:
//     [OK]     Artifact Untagged Content (page_objects: 71)
//     [OK]     Fix Fonts (fonts: 4)
//     ...
//
// Note: the live log writes a line when the progress text changes, so consecutive actions with
// the same title show as one line there. The summary lists every action.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using PDFixSDK.Pdfix;

namespace PDFix.App.Module
{
    class BatchCommandLog
    {
        // Writes every line to the console and to the log file.
        class Log : IDisposable
        {
            private readonly StreamWriter file;

            public Log(string path)
            {
                file = new StreamWriter(path, false, new UTF8Encoding(false));
            }

            public void Write(string line)
            {
                Console.WriteLine(line);
                file.WriteLine(line);
            }

            public void Dispose()
            {
                file.Dispose();
            }
        }

        // Listens to kEventProgressDidChange of one document while a batch command runs.
        // Create it before PsCommand.Run() and dispose it after the run.
        class CommandProgressLogger : IDisposable
        {
            private readonly Pdfix pdfix;
            private readonly Log log;
            private readonly PsProgressControl progress;
            private readonly PdfEventProc callback;  // keep the delegate alive while registered
            private readonly Stopwatch stopwatch = Stopwatch.StartNew();
            private readonly int processId;
            private string lastText = "";

            public CommandProgressLogger(Pdfix pdfix, PdfDoc doc, Log log)
            {
                this.pdfix = pdfix;
                this.log = log;
                progress = doc.GetProgressControl();
                if (progress == null)
                    throw new Exception(pdfix.GetError());

                callback = OnProgressDidChange;
                if (!pdfix.RegisterEvent(PdfEventType.kEventProgressDidChange, callback, null))
                    throw new Exception(pdfix.GetError());

                // Start the root process. The command runs its actions as sub-processes of it, so
                // the progress value goes from 0 to 1 over the whole batch (PDFix CLI and Desktop
                // do the same).
                processId = progress.StartProcess(1);
            }

            public void Dispose()
            {
                progress.EndProcess(processId);
                pdfix.UnregisterEvent(PdfEventType.kEventProgressDidChange, callback, null);
            }

            private void OnProgressDidChange(IntPtr data)
            {
                // exceptions must not escape a callback called from native code
                try
                {
                    // GetType_() is PsEvent::GetType (renamed in .NET, object.GetType() is taken)
                    PsEvent ev = pdfix.GetEvent();
                    if (ev == null || ev.GetType_() != PdfEventType.kEventProgressDidChange)
                        return;
                    // ignore progress of other documents
                    if (!ReferenceEquals(ev.GetProgressControl(), progress))
                        return;
                    LogProgress();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[WARNING]: progress callback failed: {ex.Message}");
                }
            }

            private void LogProgress()
            {
                string text = progress.GetText();
                // The event is emitted also when only the progress value moves. Log a line only
                // when the text changes, i.e. when a new action or step starts.
                if (string.IsNullOrEmpty(text) || text == lastText)
                    return;
                lastText = text;

                int percent = (int)Math.Round(progress.GetState() * 100);
                log.Write($"[{stopwatch.Elapsed:mm\\:ss\\.fff}] [{percent,3}%] {text}");
            }
        }

        // Reads the command output JSON (PsCommand.SaveOutputToStream).
        private static JsonDocument ReadOutput(Pdfix pdfix, PsCommand command)
        {
            PsStream stm = pdfix.CreateMemStream();
            if (stm == null)
                return null;
            try
            {
                if (!command.SaveOutputToStream(stm, PsDataFormat.kDataFormatJson, Pdfix.kSaveUncompressed))
                    return null;
                byte[] buffer = new byte[stm.GetSize()];
                if (buffer.Length == 0 || !stm.Read(0, buffer))
                    return null;
                return JsonDocument.Parse(buffer);
            }
            catch (JsonException)
            {
                return null;  // no or invalid output, nothing to summarize
            }
            finally
            {
                stm.Destroy();
            }
        }

        // Writes the result of every action of the batch.
        private static void LogSummary(Pdfix pdfix, PsCommand command, Log log)
        {
            // using statement, not a using declaration: the net48 build compiles as C# 7.3
            using (JsonDocument output = ReadOutput(pdfix, command))
            {
                if (output == null ||
                    !output.RootElement.TryGetProperty("commands", out JsonElement commands) ||
                    commands.ValueKind != JsonValueKind.Array)
                    return;

                log.Write("Summary:");
                foreach (JsonElement cmd in commands.EnumerateArray())
                {
                    string title = GetString(cmd, "title");
                    if (string.IsNullOrEmpty(title))
                        title = GetString(cmd, "name") ?? "action";

                    int exitCode = 0;
                    string message = "";
                    if (cmd.TryGetProperty("status", out JsonElement status))
                    {
                        int.TryParse(GetString(status, "exit_code"), out exitCode);
                        message = GetString(status, "message") ?? "";
                    }

                    if (exitCode != 0)
                    {
                        log.Write($"  [FAILED] {title} - {message}");
                        continue;
                    }

                    var changes = new List<string>();
                    if (cmd.TryGetProperty("report", out JsonElement report) &&
                        report.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty item in report.EnumerateObject())
                            changes.Add($"{item.Name}: {item.Value}");
                    }
                    log.Write($"  [OK]     {title}" + (changes.Count > 0 ? $" ({string.Join(", ", changes)})" : ""));
                }
            }
        }

        // string or number value of a JSON property, null when missing
        private static string GetString(JsonElement obj, string name)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement value))
                return null;
            return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
        }

        // Run a batch command (JSON with "actions") on a PDF and write a readable log of its
        // progress: one line per action / step the SDK reports, followed by a per-action summary.
        // The log is written to the console and to logPath.
        public static void Run(
            string openPath,     // source PDF document
            string savePath,     // output PDF document
            string commandPath,  // batch command JSON (e.g. make-accessible.json)
            string logPath)      // output log file
        {
            Pdfix pdfix = PdfixEngine.Instance;
            PdfDoc doc = null;
            PsStream cmdStm = null;

            Log log = new Log(logPath);
            try
            {
                log.Write($"Batch command: {commandPath}");
                log.Write($"Document: {openPath}");

                doc = pdfix.OpenDoc(openPath, "");
                if (doc == null)
                    throw new Exception(pdfix.GetError());

                PsCommand command = doc.GetCommand();
                if (command == null)
                    throw new Exception(pdfix.GetError());

                cmdStm = pdfix.CreateFileStream(commandPath, PsFileMode.kPsReadOnly);
                if (cmdStm == null || !command.LoadParamsFromStream(cmdStm, PsDataFormat.kDataFormatJson))
                    throw new Exception(pdfix.GetError());

                bool ok;
                string error = "";
                // log progress only while the command runs
                using (new CommandProgressLogger(pdfix, doc, log))
                {
                    ok = command.Run();
                    if (!ok)
                        error = pdfix.GetError();  // read the SDK error before other calls reset it
                }

                // the output is available also when an action failed
                LogSummary(pdfix, command, log);

                if (!ok)
                {
                    log.Write($"Batch command failed: {error}");
                    throw new Exception(error);
                }

                if (!doc.Save(savePath, Pdfix.kSaveFull))
                    throw new Exception(pdfix.GetError());
                log.Write($"Saved: {savePath}");
            }
            finally
            {
                if (cmdStm != null)
                    cmdStm.Destroy();
                if (doc != null)
                    doc.Close();
                log.Dispose();
            }
        }
    }
}
