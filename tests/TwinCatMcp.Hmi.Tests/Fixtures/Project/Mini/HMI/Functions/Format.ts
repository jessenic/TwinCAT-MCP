module TcHmi.Functions.HMI {
    // import { notReal } from './commented-out';
    export function Format(value: number): string {
        return value.toFixed(1);
    }
}
TcHmi.Functions.registerFunctionEx('Format', 'TcHmi.Functions.HMI', TcHmi.Functions.HMI.Format);