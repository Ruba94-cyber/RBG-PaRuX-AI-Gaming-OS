using System;

namespace PaRuX.Services;

internal sealed class AuditReadDeniedException() : Exception("Core denied the audit read.") { }
