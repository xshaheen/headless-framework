// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Testing.Tests;

namespace Tests.Core;

public sealed class ExecutableFinderTests : TestBase
{
    [Fact]
    public void should_skip_non_executable_files_on_unix_and_return_executable_ones()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix execute-bit permissions apply only on non-Windows.");
            return;
        }

        // given
        var tempDir = Path.Combine(Path.GetTempPath(), $"headless-exec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var nonExecName = $"headless-nonexec-{Guid.NewGuid():N}";
            var nonExecPath = Path.Combine(tempDir, nonExecName);
            File.WriteAllText(nonExecPath, "#!/bin/sh\necho hi\n");
            File.SetUnixFileMode(
                nonExecPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
            );

            var execName = $"headless-exec-{Guid.NewGuid():N}";
            var execPath = Path.Combine(tempDir, execName);
            File.WriteAllText(execPath, "#!/bin/sh\necho hi\n");
            File.SetUnixFileMode(
                execPath,
                UnixFileMode.UserRead
                    | UnixFileMode.UserWrite
                    | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead
                    | UnixFileMode.OtherRead
            );

            // when / then
            ExecutableFinder.GetFullExecutablePath(nonExecName, tempDir).Should().BeNull();
            ExecutableFinder.GetFullExecutablePath(execName, tempDir).Should().Be(Path.GetFullPath(execPath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void should_not_resolve_from_current_directory_when_working_directory_is_empty()
    {
        // given - place a genuinely executable file in the current directory so the test fails if "" resolves to CWD
        var fileName = OperatingSystem.IsWindows()
            ? $"headless-cwd-{Guid.NewGuid():N}.cmd"
            : $"headless-cwd-{Guid.NewGuid():N}";
        var filePath = Path.Combine(Directory.GetCurrentDirectory(), fileName);
        File.WriteAllText(filePath, OperatingSystem.IsWindows() ? "@echo off\r\n" : "#!/bin/sh\necho hi\n");

        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    filePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                );
            }

            // when - an empty workingDirectory must be ignored rather than resolving relative to CWD
            var result = ExecutableFinder.GetFullExecutablePath(fileName, workingDirectory: "");

            // then
            result.Should().BeNull();
        }
        finally
        {
            File.Delete(filePath);
        }
    }
}
