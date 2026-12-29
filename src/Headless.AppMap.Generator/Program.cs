// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.AppMap.Generator;

// The build reads UTF-8, whatever the code page of the console is.
await using var output = new StreamWriter(
    Console.OpenStandardOutput(),
    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
);

return AppMapTool.Run(args[0], isUpdate: args is [_, "--update"], output);
