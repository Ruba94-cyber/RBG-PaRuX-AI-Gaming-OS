using System;

namespace PaRuX.Services;

internal sealed class AuditReadDeniedException() : Exception("Core denied the audit read.") { }

internal sealed class AuditReadInterruptedException() : Exception("The local audit read was interrupted.") { }
