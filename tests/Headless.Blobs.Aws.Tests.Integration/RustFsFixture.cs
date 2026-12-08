// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;

namespace Tests;

[CollectionDefinition]
public sealed class RustFsFixture : HeadlessRustFsFixture, ICollectionFixture<RustFsFixture>;
