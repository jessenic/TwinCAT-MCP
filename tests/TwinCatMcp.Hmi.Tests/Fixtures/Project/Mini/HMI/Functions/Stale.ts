module TcHmi.Functions.HMI {
    // import { notReal } from './commented-out';
    export function Stale(value: number): string {
        return value.toFixed(1);
    }
}
TcHmi.Functions.registerFunctionEx('Stale', 'TcHmi.Functions.HMI', TcHmi.Functions.HMI.Stale);