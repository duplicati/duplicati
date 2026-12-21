// Copyright (C) 2026, The Duplicati Team
// https://duplicati.com, hello@duplicati.com
// 
// Permission is hereby granted, free of charge, to any person obtaining a 
// copy of this software and associated documentation files (the "Software"), 
// to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, 
// and/or sell copies of the Software, and to permit persons to whom the 
// Software is furnished to do so, subject to the following conditions:
// 
// The above copyright notice and this permission notice shall be included in 
// all copies or substantial portions of the Software.
// 
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS 
// OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, 
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE 
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER 
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING 
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Duplicati.Library.AutoUpdater;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Service
{
    public class Runner : IDisposable
    {
        private readonly System.Threading.Thread m_thread;
        private volatile bool m_terminate = false;
        private volatile bool m_softstop = false;
        private System.Diagnostics.Process? m_process;
        private readonly Action? m_onStartedAction;
        private readonly Action<int?>? m_onStoppedAction;
        private readonly Action<string, bool> m_reportMessage;
        private readonly string[] m_secretArgs;

        private readonly object m_writelock = new object();
        private BlockingCollection<string>? m_stdoutLines;
        private readonly string[] m_cmdargs;
        private readonly PackageHelper.NamedExecutable m_executable;


        private readonly int WAIT_POLL_TIME = (int)TimeSpan.FromMinutes(15).TotalMilliseconds;

        private readonly bool m_inProcess;
        private readonly CancellationTokenSource m_inProcessStopCts = new();
        private readonly Func<CancellationToken, int>? m_inProcessRunOverride;

        public Runner(
            PackageHelper.NamedExecutable executable,
            string[] cmdargs,
            bool inProcess,
            Action? onStartedAction = null,
            Action<int?>? onStoppedAction = null,
            Action<string, bool>? logMessage = null,
            string[]? secretArgs = null
        )
            : this(executable, cmdargs, inProcess, onStartedAction, onStoppedAction, logMessage, secretArgs, null)
        {
        }

        internal Runner(
            PackageHelper.NamedExecutable executable,
            string[] cmdargs,
            bool inProcess,
            Action? onStartedAction,
            Action<int?>? onStoppedAction,
            Action<string, bool>? logMessage,
            string[]? secretArgs,
            Func<CancellationToken, int>? inProcessRunOverride
        )
        {
            // Secret arguments, such as a password, are passed to an in-process run only, and are not logged.
            // A spawned process would show them in its command line
            if (secretArgs != null && secretArgs.Length > 0 && !inProcess)
                throw new ArgumentException("Secret arguments can only be passed to an in-process run", nameof(secretArgs));

            m_inProcess = inProcess;
            m_onStartedAction = onStartedAction;
            m_onStoppedAction = onStoppedAction;
            m_reportMessage = logMessage ?? ((x, y) => Console.WriteLine(x));
            m_secretArgs = secretArgs ?? [];
            m_executable = executable;
            m_inProcessRunOverride = inProcessRunOverride;

            m_cmdargs = cmdargs;
            m_thread = new System.Threading.Thread(m_inProcess ? RunInProcess : RunSpawned);
            m_thread.IsBackground = true;
            m_thread.Name = "Server Runner";
            m_thread.Start();
        }

        private void RunInProcess()
        {
            // The exit code passed to the stopped callback when the run ended on its own with an
            // error, that is, without being asked to stop; null otherwise. A run that ends on its
            // own with code 0 (for example to let an update replace the files) is not a failure
            int? failedExitCode = null;
            try
            {
                m_reportMessage(string.Format("Starting in-process {0} with cmd args {1}", m_executable, string.Join(Environment.NewLine, m_cmdargs ?? new string[0])), false);

                m_onStartedAction?.Invoke();

                var exitCode = 0;
                if (!m_terminate && !m_softstop && !m_inProcessStopCts.IsCancellationRequested)
                {
                    var args = (m_cmdargs ?? []).Concat(m_secretArgs).ToArray();
                    if (m_inProcessRunOverride != null)
                    {
                        exitCode = m_inProcessRunOverride(m_inProcessStopCts.Token);
                    }
                    else if (m_executable == PackageHelper.NamedExecutable.Server)
                    {
                        exitCode = Server.Program.Main(null, args, m_inProcessStopCts.Token);
                    }
                    else if (m_executable == PackageHelper.NamedExecutable.Agent)
                    {
                        exitCode = Agent.Program.MainAsync(args, m_inProcessStopCts.Token).ConfigureAwait(false).GetAwaiter().GetResult();
                    }
                    else
                        throw new NotImplementedException($"In-process execution of {m_executable} is not implemented");
                }

                if (!m_terminate && !m_softstop)
                {
                    if (exitCode != 0)
                        failedExitCode = exitCode;
                    m_reportMessage($"In-process execution ended unexpectedly with exit code {exitCode}", true);
                }
            }
            catch (Exception ex)
            {
                m_reportMessage(string.Format("In-process execution has failed with error message: {0}", ex), true);

                // An exception thrown before the server or agent could turn it into an exit code
                // is a failure too, unless the run was asked to stop
                if (!m_terminate && !m_softstop)
                    failedExitCode = Server.Program.EXITCODE_CRASHED;
                throw;
            }
            finally
            {
                m_onStoppedAction?.Invoke(failedExitCode);
            }
        }

        private void RunSpawned()
        {
            var path = System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location) ?? "";
            var exec = System.IO.Path.Combine(path, PackageHelper.GetExecutableName(m_executable));
            // Preserve order, but ensure the ping-pong-keepalive is set
            var cmdargs = (m_cmdargs ?? [])
                .Concat(["--ping-pong-keepalive=true"])
                .ToArray();

            var firstRun = true;
            var startAttempts = 0;

            try
            {
                while (!m_terminate && !m_softstop)
                {
                    if (!System.IO.File.Exists(exec))
                    {
                        m_reportMessage(string.Format("File not found {0}", exec), true);
                        return;
                    }

                    try
                    {
                        if (!firstRun)
                            m_reportMessage(string.Format("Attempting to restart server process: {0}", exec), true);

                        m_reportMessage(string.Format("Starting process {0} with cmd args {1}", exec, string.Join(Environment.NewLine, cmdargs)), false);

                        var pr = new System.Diagnostics.ProcessStartInfo(exec, cmdargs)
                        {
                            UseShellExecute = false,
                            RedirectStandardInput = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = false,
                            WorkingDirectory = path
                        };
                        // The child reports the executable the user started, not itself
                        pr.Environment[PackageHelper.ENTRY_ASSEMBLY_ENV_NAME] = PackageHelper.EntryAssemblyName;

                        // Declare ourselves as the host, so the update helper can stop the respawn loop
                        pr.Environment[HostEnvironment.HostKindEnvName] = HostEnvironment.HostKindServiceWrapper;
                        pr.Environment[HostEnvironment.HostPidEnvName] = Environment.ProcessId.ToString();

                        if (!m_terminate)
                        {
                            m_process = System.Diagnostics.Process.Start(pr) ?? throw new InvalidOperationException($"Failed to start {exec}");
                            StartStdoutReader(m_process);
                        }

                        if (firstRun && m_onStartedAction != null)
                        {
                            PingProcess();
                            m_onStartedAction();
                        }
                        firstRun = false;

                        var process = m_process ?? throw new InvalidOperationException("The server process is not started");
                        while (!process.HasExited)
                        {
                            process.WaitForExit(WAIT_POLL_TIME);
                            if (!process.HasExited)
                            {
                                if (m_terminate)
                                    process.Kill();
                                else
                                    PingProcess();
                            }
                        }

                        if (process.ExitCode != 0)
                            m_reportMessage(string.Format("Process has exited with code {0}", process.ExitCode), true);
                        else if (!m_terminate)
                            m_reportMessage("Process has exited without an error code", true);
                    }
                    catch (Exception ex)
                    {
                        m_reportMessage(string.Format("Process has failed with error message: {0}", ex), true);

                        if (firstRun)
                        {
                            startAttempts++;
                            if (startAttempts > 5)
                            {
                                m_reportMessage("Too many startup attempts, giving up", true);
                                m_terminate = true;
                            }
                        }
                    }

                    // Throttle restarts
                    if (!m_terminate)
                        System.Threading.Thread.Sleep(TimeSpan.FromSeconds(10));
                }
            }
            finally
            {
                if (m_onStoppedAction != null)
                    m_onStoppedAction(null);
            }
        }

        /// <summary>
        /// Reads the server stdout on a thread, so the update-pending line is seen outside of a ping
        /// </summary>
        private void StartStdoutReader(System.Diagnostics.Process process)
        {
            var lines = m_stdoutLines = new BlockingCollection<string>();
            var reader = process.StandardOutput;
            var t = new System.Threading.Thread(() =>
            {
                try
                {
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (string.Equals(line.Trim(), HostEnvironment.ServiceWrapperUpdatePendingLine, StringComparison.OrdinalIgnoreCase))
                        {
                            m_reportMessage("The server is being updated, it will not be restarted by this process", true);
                            m_softstop = true;
                        }
                        else
                        {
                            lines.Add(line);
                        }
                    }
                }
                catch
                {
                }
                finally
                {
                    lines.CompleteAdding();
                }
            })
            {
                IsBackground = true,
                Name = "Server stdout reader"
            };
            t.Start();
        }

        private void PingProcess()
        {
            var process = m_process ?? throw new InvalidOperationException("The server process is not started");
            var lines = m_stdoutLines ?? throw new InvalidOperationException("The server process is not started");
            for (var n = 0; n < 5; n++)
            {
                lock (m_writelock)
                {
                    process.StandardInput.WriteLine("ping");
                    process.StandardInput.Flush();
                }

                try
                {
                    if (lines.TryTake(out _, TimeSpan.FromMinutes(1)))
                        return;
                }
                catch (InvalidOperationException)
                {
                    // Reader completed, the process is gone
                    break;
                }
            }

            // Not responding, stop it
            process.Kill();
            throw new Exception("Process timed out!");
        }

        public void Wait()
        {
            if (Thread.CurrentThread.ManagedThreadId == m_thread.ManagedThreadId)
                return;

            m_thread.Join();
        }

        /// <summary>
        /// Waits up to <paramref name="timeout"/> for the runner thread to finish.
        /// Returns <c>true</c> immediately if called on the runner thread itself to avoid self-deadlock.
        /// </summary>
        public bool Wait(TimeSpan timeout)
        {
            if (Thread.CurrentThread.ManagedThreadId == m_thread.ManagedThreadId)
                return true;

            return m_thread.Join(timeout);
        }

        public void Stop()
        {
            m_softstop = true;
            if (m_inProcess)
            {
                m_inProcessStopCts.Cancel();
            }
            else
            {
                lock (m_writelock)
                {
                    if (m_process != null)
                    {
                        m_process.StandardInput.WriteLine("shutdown");
                        m_process.StandardInput.Flush();
                    }
                }
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}

