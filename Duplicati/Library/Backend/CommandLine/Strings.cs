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
using Duplicati.Library.Localization.Short;
namespace Duplicati.Library.Backend.Strings
{
    // The placeholders and the braces are arguments, so they are shown the same whether or not the text is translated
    internal static class CommandLineBackend
    {
        public static string DisplayName => LC.L(@"Command line tool");
        public static string Description => LC.L(@"This backend runs a command line tool to list, upload, download and delete the remote files, for a storage that {AppName} does not support itself but that has a command line tool. Each operation is a command given in its own option. The command is split into arguments as a command line is, and the arguments are passed to the tool as they are, without a shell. In the command, {0} is the folder of the destination url, {1} is the name of the remote file, {2} is the two joined with a slash, and {3} is the local file to upload from or download to. Write {4} and {5} for literal braces.", "{path}", "{remotename}", "{remotepath}", "{localfile}", "{{", "}}");
        public static string ListCommandShort => LC.L(@"Command that lists the files");
        public static string ListCommandLong => LC.L(@"The command that lists the remote files, such as: tool list {0}. It must write a JSON array to its output, with an object for each file. Each object has the name of the file in ""Name"", and can have the size in bytes in ""Size"", the time it was changed in ""ModTime"" and true in ""IsDir"" for a folder. This is the format of ""rclone lsjson"".", "{path}");
        public static string GetCommandShort => LC.L(@"Command that downloads a file");
        public static string GetCommandLong => LC.L(@"The command that downloads a remote file to a local file, such as: tool download {0} {1}.", "{remotepath}", "{localfile}");
        public static string PutCommandShort => LC.L(@"Command that uploads a file");
        public static string PutCommandLong => LC.L(@"The command that uploads a local file to a remote file, such as: tool upload {0} {1}.", "{localfile}", "{remotepath}");
        public static string DeleteCommandShort => LC.L(@"Command that deletes a file");
        public static string DeleteCommandLong => LC.L(@"The command that deletes a remote file, such as: tool delete {0}.", "{remotepath}");
        public static string CreateFolderCommandShort => LC.L(@"Command that creates the folder");
        public static string CreateFolderCommandLong => LC.L(@"The command that creates the folder of the destination, such as: tool mkdir {0}. It is run when the list command reports that the folder is missing. Without it, the folder must exist before the first backup.", "{path}");
        public static string SuccessExitCodesShort => LC.L(@"Exit codes of success");
        public static string SuccessExitCodesLong => LC.L(@"The exit codes that mean that a command succeeded, separated by commas. Any other exit code fails the operation, with the error output of the command in the message.");
        public static string MissingExitCodesShort => LC.L(@"Exit codes of a missing file");
        public static string MissingExitCodesLong => LC.L(@"The exit codes that mean that the remote folder or file does not exist, separated by commas. From the list command they mean that the folder is missing, so it can be created, and from the download and delete commands that the file is missing.");
        public static string ListEntryWithoutName => LC.L(@"An entry written by the list command has no ""Name""");
        public static string MissingCommand(string option) => LC.L(@"The command line tool backend needs the option --{0}", option);
        public static string EmptyCommand(string option) => LC.L(@"The option --{0} does not name a program", option);
        public static string UnknownPlaceholder(string placeholder, string option) => LC.L(@"The placeholder {0} in --{1} is not known. The placeholders are {2}, {3}, {4} and {5}. Write {6} and {7} for literal braces.", "{" + placeholder + "}", option, "{path}", "{remotename}", "{remotepath}", "{localfile}", "{{", "}}");
        public static string PlaceholderNotAvailable(string placeholder, string option) => LC.L(@"The placeholder {0} cannot be used in --{1}", "{" + placeholder + "}", option);
        public static string UnclosedBrace(string option) => LC.L(@"The option --{0} has a brace that is not closed. Write {1} and {2} for literal braces.", option, "{{", "}}");
        public static string InvalidExitCodes(string value) => LC.L(@"The exit codes ""{0}"" are not whole numbers separated by commas", value);
        public static string CommandFailed(string program, int exitCode, string error) => LC.L(@"The command {0} ended with exit code {1}: {2}", program, exitCode, error);
        public static string CommandTimedOut(string program, TimeSpan timeout) => LC.L(@"The command {0} did not end within {1}", program, timeout);
        public static string InvalidListOutput(string error, string output) => LC.L(@"The list command did not write a JSON array of files ({0}). It wrote: {1}", error, output);
    }
}
