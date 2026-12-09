# Third-party notices

Princz.Outbox includes code adapted from the projects below.

## dotnet/runtime

Revision: v10.0.15, commit a3788b72495457354b64ca8040b6ded5ff6ca4f9 (https://github.com/dotnet/runtime).

Adapted file:

- `src/libraries/System.Private.CoreLib/src/System/Runtime/CompilerServices/PoolingAsyncValueTaskMethodBuilderT.cs`,
  into `Threading/SharedPoolValueTaskMethodBuilder.cs` and `Threading/SharedPoolBox.cs`.

`src/libraries/System.Private.CoreLib/src/System/Threading/Tasks/Sources/ManualResetValueTaskSourceCore.cs` is used
only through its public API; no code from it is copied.

```
The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## ProtoPromise

The design of a box pool shared by all threads (`Threading/BoxPool.cs`) follows ProtoPromise by Tim Cassell
(https://github.com/timcassell/ProtoPromise). The pool is written for this library; no ProtoPromise code is copied or
adapted.
