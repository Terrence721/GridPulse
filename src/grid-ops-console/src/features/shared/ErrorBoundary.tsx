import { Component } from "react";
import type { ErrorInfo, ReactNode } from "react";

interface ErrorBoundaryProps {
  children: ReactNode;
}

interface ErrorBoundaryState {
  hasError: boolean;
}

// React's only mechanism for containing a render-time throw: without this, one
// bad component unmounts the whole console and the operator sees a blank page.
// Scoped at App so a crash in any feature route degrades to this message
// instead of taking the navigation shell down with it.
class ErrorBoundary extends Component<ErrorBoundaryProps, ErrorBoundaryState> {
  constructor(props: ErrorBoundaryProps) {
    super(props);
    this.state = { hasError: false };
  }

  static getDerivedStateFromError(): ErrorBoundaryState {
    return { hasError: true };
  }

  componentDidCatch(error: Error, errorInfo: ErrorInfo) {
    // Surfaced to the console log; Aspire's OTel pipeline picks console output
    // up, so the stack lands with the rest of the service telemetry.
    console.error("ErrorBoundary caught an error", error, errorInfo.componentStack);
  }

  render() {
    if (this.state.hasError) {
      return (
        <div role="alert" className="p-6 text-slate-900">
          <h1 className="text-lg font-semibold">Something went wrong</h1>
          <p className="text-sm text-slate-600">
            The console hit an unexpected error. Reload the page to try again.
          </p>
        </div>
      );
    }
    return this.props.children;
  }
}

export default ErrorBoundary;
export { ErrorBoundary };